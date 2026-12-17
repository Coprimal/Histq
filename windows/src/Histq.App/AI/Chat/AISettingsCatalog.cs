// The AI chat's settings catalog: one row per switch and choice of Settings › General, Appearance, AI and Terminal (the
// AI may propose a value
// for it), and one locked row per setting only the user may change (a key, a binary Histq runs, a prompt, a privacy
// switch, the Profiles / SSH / Integrations pages), which the AI can only point to. Each row has a stable id (saved in
// chats), its Settings location (the page, the row Open in Settings reveals, and the path a card shows), its
// `AISettingDescriptor` for `AISettingsTools`, and for a changeable row its read and write of the preference the page
// uses. Values are the strings the tools pass: "on"/"off", a choice's stored value, numbers as their digits ("3",
// "30000"). Nothing is written until Apply, which decodes the call again through `AISettingsTools.Decode` against the
// rows of that moment and refuses a locked row or a value no longer allowed. Ported from AISettingsCatalog.swift at
// ee39bcc (reading 52-153, rows 154-283, row builders 284-476; 75c71c7, fcbd257, 33aa404); the General and Appearance
// rows ported from AISettingsCatalog.swift at d4ecc67 (M11 task 5.3).
//
// Windows:
// - Only the rows Windows' Settings has: the General page (GeneralFetchPane; its default profile, merge tool and git
//   executable locked), the Appearance page (AppearancePane, M11 task 5.3; Author emojis and the Sidebar rows are
//   absent, as the page has no such rows yet), the AI page (AIPane), the Terminal page (TerminalPane; its shell
//   locked), and the Profiles, SSH and Integrations pages. Windows only (M11 task 7.1; the Mac's catalog has no such
//   row): the Keyboard Shortcuts page (ShortcutsPane), locked, so the chat can point to it but never changes a key.
// - The terminal font's choices are "" (the default) and the installed monospaced families, listed once off the UI
//   thread (MonospaceFonts) at the first settings tool call or the first check of a font proposal, then the rows are
//   built again; until then only "" is allowed, so a font proposal is refused rather than checked against nothing. As
//   for the other numbers, a font, size or scrollback set by hand reads as itself but is not offered.
// - The rows whose value an open window holds are written through its WindowManager setter, as the Appearance page
//   writes them: the layout (SetLayoutPreset, only a change: Focus picked in Focus would leave it), the tab position
//   (SetTabPosition), the row height (SetRowDensity), the date format (SetDateFormat), the lane colors
//   (SetLaneColors), the other worktrees' fading (SetFadeOtherWorktrees), the avatars (SetAvatarMode) and the graph
//   columns (SetGraphColumns); "Show AI features" through AISetup.SetShowFeatures; the others through
//   WindowManager.SetPreference.
// - "Default tab icon" takes one emoji (TabEmoji.Normalized of the value, which must be one already) or "" (the book);
//   an uploaded image reads as "image", which no proposal can write, and a proposal of an image reference is refused.
// - The rows are fixed but for the provider rows' group (the active provider's); the values they show live in one
//   snapshot, read off the UI thread at startup and again on the preference write worker after each write of a catalog
//   key (WindowManager.PreferenceChanged, as AISetup follows its switches), then swapped in one step: the UI thread
//   never waits on a preference write. Each swap bumps `Revision` and raises `Changed` on the UI thread, so a card
//   showing a current value draws it again, and a proposal is checked again against the rows of now.
// - A row's location is its Settings page id and its row tag (the catalog id; null for a whole page or a group),
//   which Open in Settings reveals through `RevealRequested` (WindowManager.RevealSetting, SettingsWindow.Reveal).
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Terminal;
using Histq.Core;
using Microsoft.UI.Dispatching;

namespace Histq.App.AI.Chat;

/// <summary>The settings the AI chat may talk about. The rows and values are read from any thread (one snapshot);
/// <see cref="Apply"/>, <see cref="Reveal"/> and <see cref="Changed"/> are the UI thread's.</summary>
internal static class AISettingsCatalog
{
    /// <summary>Where Settings shows a row: the page (<see cref="SettingsPanes"/> id), the row's tag (the catalog id;
    /// null for a whole page or a group), the path a card shows ("AI › Chat › Catch Up warning above") and the title of
    /// the group it is in as the page shows it (null for none), which a reveal falls back to.</summary>
    internal sealed record Location(string PaneId, string? RowId, string Path, string? Group = null);

    /// <summary>What <see cref="Apply"/> changed: the tool values and their labels, before and after.</summary>
    internal sealed record Change(string Old, string New, string OldLabel, string NewLabel);

    /// <summary>Why a proposal can't be applied.</summary>
    internal enum Refusal
    {
        /// <summary>The row is gone, or its value is no longer allowed.</summary>
        NotAllowed,

        /// <summary>The row is locked: only the user changes it, in Settings.</summary>
        Locked,
    }

    /// <summary>One catalog row. <see cref="Read"/> (off the UI thread) and <see cref="Write"/> (UI thread) take and
    /// give tool values; a locked row has neither.</summary>
    internal sealed class Row(
        AISettingDescriptor descriptor, Location location, Func<Preferences, string>? read,
        Action<WindowManager, string>? write, Func<string, string>? label = null,
        Func<string, string?>? canonical = null)
    {
        internal AISettingDescriptor Descriptor { get; } = descriptor;

        internal Location Location { get; } = location;

        internal Func<Preferences, string>? Read { get; } = read;

        internal Action<WindowManager, string>? Write { get; } = write;

        /// <summary>The value as Settings names it ("Errors only", "10k tokens", "On").</summary>
        internal Func<string, string> Label { get; } = label ?? (value => value);

        /// <summary>The value a text row writes for an allowed one; null refuses it (a text row's own rule).</summary>
        internal Func<string, string?>? Canonical { get; } = canonical;

        internal string Id => Descriptor.Id;
    }

    /// <summary>The rows of one moment and their values by id (changeable rows only, once read).</summary>
    private sealed record Snapshot(int Revision, IReadOnlyList<Row> Rows, IReadOnlyDictionary<string, string> Values,
        bool Loaded)
    {
        internal IReadOnlyList<AISettingDescriptor> Descriptors { get; } = [.. Rows.Select(row => row.Descriptor)];

        internal Row? RowOf(string id) => Rows.FirstOrDefault(row => string.Equals(row.Id, id, StringComparison.Ordinal));
    }

    private sealed record Pane(string Id, string Title);

    private static readonly Pane General = new("general", "General");
    private static readonly Pane Appearance = new("appearance", "Appearance");
    private static readonly Pane AI = new("ai", "AI");
    private static readonly Pane Terminal = new("terminal", "Terminal");
    private static readonly Pane Profiles = new("profiles", "Profiles");
    private static readonly Pane Ssh = new("ssh", "SSH");
    private static readonly Pane Integrations = new("integrations", "Integrations");
    private static readonly Pane Shortcuts = new("shortcuts", "Keyboard Shortcuts");

    /// <summary>The preferences the rows read (and the active provider, whose group the provider rows point at): a write
    /// of one reads the values again. Never changed at run time (QaAISettingCardRun counts its writes by it); a new
    /// row's key joins it here.</summary>
    internal static readonly HashSet<PrefKey> Keys =
    [
        PrefKey.PullMode, PrefKey.AutoStash, PrefKey.AutoFetchMinutes, PrefKey.PruneOnFetch,
        PrefKey.AutoUpdateSubmodules, PrefKey.ToastLevel, PrefKey.TabPosition, PrefKey.DefaultTabEmoji,
        PrefKey.DefaultTabIconColor, PrefKey.LayoutPreset, PrefKey.CardBorders, PrefKey.AvatarMode, PrefKey.DateFormat,
        PrefKey.RowDensity, PrefKey.TextSize, PrefKey.CommitOrder, PrefKey.LaneColors, PrefKey.GraphFadeOtherWorktrees,
        PrefKey.GraphShowMessage, PrefKey.GraphShowAuthor, PrefKey.GraphShowDate, PrefKey.FileListMode,
        PrefKey.ShowFileSizes, PrefKey.CommitBoxPosition, PrefKey.StagedPosition, PrefKey.DiffDefaultMode,
        PrefKey.DiffIgnoreWhitespace, PrefKey.CodeFontSize, PrefKey.DiffWrapLines, PrefKey.AiShowFeatures,
        PrefKey.AiProvider, PrefKey.AiResponseLanguage, PrefKey.AiCommitLanguage, PrefKey.AiCommitSummaryOnly,
        PrefKey.AiCatchUpWarnTokens, PrefKey.TerminalFontName, PrefKey.TerminalFontSize, PrefKey.TerminalCursor,
        PrefKey.TerminalScrollback, PrefKey.TerminalBoldText, PrefKey.TerminalOpenWithNewTab,
    ];

    private const string TerminalFontId = "terminal_font";

    /// <summary>The installed monospaced families, listed once (<see cref="FontsListed"/>); empty until then.</summary>
    private static IReadOnlyList<string> s_fonts = [];

    /// <summary>Lists the fonts on a worker, once, then builds the rows again with them. Started by the first settings
    /// tool call or font check; never faults (MonospaceFonts never throws, Reload catches).</summary>
    private static readonly Lazy<Task> FontsListed = new(() => Task.Run(async () =>
    {
        Volatile.Write(ref s_fonts, await MonospaceFonts.ListAsync().ConfigureAwait(false));
        if (s_manager is { } manager)
            Reload(manager.Preferences);
    }));

    /// <summary>Taken by the workers that read the values (never by the UI thread: a read may wait for a preference
    /// write).</summary>
    private static readonly Lock s_gate = new();
    private static readonly TaskCompletionSource s_loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Snapshot s_snapshot = new(0, Build(AIProvider.OpenAI, []), new Dictionary<string, string>(), false);
    private static int s_revision;
    private static WindowManager? s_manager;
    private static DispatcherQueue? s_dispatcher;

    /// <summary>Every row's id, in the pages' order (the ids never depend on a preference).</summary>
    internal static IReadOnlyList<string> Ids { get; } = [.. Build(AIProvider.OpenAI, []).Select(row => row.Id)];

    /// <summary>Bumped by every new snapshot (a catalog preference written, Apply): a card checks its proposal
    /// again.</summary>
    internal static int Revision => Volatile.Read(ref s_snapshot).Revision;

    /// <summary>The values were read once.</summary>
    internal static bool IsLoaded => Volatile.Read(ref s_snapshot).Loaded;

    /// <summary>A new snapshot (values or rows) is in place. UI thread.</summary>
    internal static event Action? Changed;

    /// <summary>A card's Open / Show in Settings, in the click's frame (the location of now). UI thread.
    /// WindowManager follows it (SettingsWindow.Reveal).</summary>
    internal static event Action<Location>? RevealRequested;

    /// <summary>Once, at startup, on the UI thread, after <see cref="AISetup.Start"/>: the rows for the active provider at
    /// once (no preference read), the values read on a worker, then followed on the preference write worker.</summary>
    internal static void Start(WindowManager manager)
    {
        if (s_manager is not null)
            return;
        s_manager = manager;
        s_dispatcher = DispatcherQueue.GetForCurrentThread();
        Volatile.Write(ref s_snapshot, new Snapshot(
            Interlocked.Increment(ref s_revision), Build(AISetup.Shared.Provider, Volatile.Read(ref s_fonts)),
            new Dictionary<string, string>(), false));
        Preferences preferences = manager.Preferences;
        // Raised for every key, on the write worker (read there, off the UI thread).
        WindowManager.PreferenceChanged += key =>
        {
            if (Keys.Contains(key))
                Reload(preferences);
        };
        _ = Task.Run(() => Reload(preferences));
    }

    /// <summary>Reads every changeable row's value (and the active provider) and swaps the snapshot in; the first read
    /// marks the catalog loaded, even when it failed (the values then stay unknown). A worker.</summary>
    private static void Reload(Preferences preferences)
    {
        try
        {
            lock (s_gate)
            {
                AIProvider provider = AIProviders.FromRawValue(preferences.Get<string>(PrefKey.AiProvider))
                                      ?? AIProvider.OpenAI;
                List<Row> rows = Build(provider, Volatile.Read(ref s_fonts));
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (Row row in rows)
                {
                    if (row.Read is { } read)
                        values[row.Id] = read(preferences);
                }

                Volatile.Write(ref s_snapshot,
                    new Snapshot(Interlocked.Increment(ref s_revision), rows, values, true));
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("AISettingsCatalog (values not read)", error);
        }
        finally
        {
            s_loaded.TrySetResult();
        }

        s_dispatcher?.TryEnqueue(() => Changed?.Invoke());
    }

    // MARK: Reading the catalog (any thread)

    /// <summary>The row <paramref name="id"/> of now; null for an id the catalog does not have.</summary>
    internal static Row? RowOf(string? id) => id is null ? null : Volatile.Read(ref s_snapshot).RowOf(id);

    /// <summary>The row's Settings location of now (the provider rows follow the active provider); null for an unknown
    /// id.</summary>
    internal static Location? LocationOf(string? id) => RowOf(id)?.Location;

    /// <summary>The row's current value as Settings shows it; null for a locked or unknown row, or before the values
    /// were read.</summary>
    internal static string? CurrentLabel(string id)
    {
        Snapshot snapshot = Volatile.Read(ref s_snapshot);
        return snapshot.RowOf(id) is { Read: not null } row && snapshot.Values.TryGetValue(id, out string? value)
            ? row.Label(value)
            : null;
    }

    /// <summary><paramref name="value"/> as Settings shows it for row <paramref name="id"/> (the card's "→ new"); null
    /// when it can't be applied, so model text never reaches the card.</summary>
    internal static string? Label(string id, string value) =>
        Validated(Volatile.Read(ref s_snapshot), id, value) is { Row: { } row, Value: { } allowed }
            ? row.Label(allowed)
            : null;

    /// <summary>The value Apply would write for <paramref name="value"/>; null when it can't be applied.</summary>
    internal static string? Check(string id, string value) =>
        Validated(Volatile.Read(ref s_snapshot), id, value).Value;

    /// <summary>Row <paramref name="id"/> already holds the value Apply would write for <paramref name="value"/> (the
    /// values read, the value allowed): a proposal card says "Already set" rather than "10 min → 10 min" with an Apply
    /// that writes nothing. Windows (M11 task 14.2): the Mac's card at d4ecc67 still shows the change.</summary>
    internal static bool IsCurrent(string id, string value)
    {
        Snapshot snapshot = Volatile.Read(ref s_snapshot);
        return snapshot.Loaded && Validated(snapshot, id, value).Value is { } allowed
            && snapshot.Values.TryGetValue(id, out string? current)
            && string.Equals(current, allowed, StringComparison.Ordinal);
    }

    // MARK: Tools

    /// <summary>One settings tool call of the chat (<see cref="AISettingsTools"/>) against the rows of now, once the
    /// values were read: lists the rows, or answers a proposal or a show with the fixed result its card goes with.
    /// Writes nothing (Apply does). Off the UI thread. Ported from RepoSession+AIChat.swift at ee39bcc
    /// (runSettingsTool, 418-445).</summary>
    internal static async Task<AIToolResult> RunToolAsync(AIToolCall call, CancellationToken ct)
    {
        if (s_manager is null)
            return AISettingsTools.Refusal.UnknownTool.ResultFor(call);
        await s_loaded.Task.WaitAsync(ct).ConfigureAwait(false);
        await FontsListed.Value.WaitAsync(ct).ConfigureAwait(false);
        Snapshot snapshot = Volatile.Read(ref s_snapshot);
        (AISettingsTools.Request? request, AISettingsTools.Refusal? refusal) =
            AISettingsTools.Decode(call, snapshot.Descriptors);
        string content;
        switch (request)
        {
            case AISettingsTools.Request.List list:
                content = AISettingsTools.ListOutput(
                    list.Row is { } row ? [row] : snapshot.Descriptors, snapshot.Values);
                break;
            case AISettingsTools.Request.Propose propose:
                if (Validated(snapshot, propose.Row.Id, propose.Value).Value is not { } allowed)
                    return AISettingsTools.Refusal.InvalidValue.ResultFor(call);
                content = snapshot.Values.TryGetValue(propose.Row.Id, out string? current)
                          && string.Equals(current, allowed, StringComparison.Ordinal)
                    ? AISettingsTools.AlreadySet
                    : AISettingsTools.Proposed;
                break;
            case AISettingsTools.Request.Locked:
                content = AISettingsTools.LockedResult;
                break;
            case AISettingsTools.Request.Show:
                content = AISettingsTools.Shown;
                break;
            default:
                return (refusal ?? AISettingsTools.Refusal.BadArguments).ResultFor(call);
        }

        return new AIToolResult(call.Id, content, false);
    }

    // MARK: Apply and reveal (UI thread)

    /// <summary>Writes <paramref name="value"/> to row <paramref name="id"/> after decoding the proposal again
    /// (<see cref="AISettingsTools.Decode"/>) against the rows and values of now, in this call (the write itself is
    /// queued on the preference worker); the change, or why nothing was written. A value equal to the current one
    /// writes nothing, as the page's control would. The snapshot takes the new value at once, so another card of the
    /// row shows it before the write lands.</summary>
    internal static (Change? Change, Refusal? Refusal) Apply(string id, string value)
    {
        Snapshot snapshot = Volatile.Read(ref s_snapshot);
        (Row? row, string? allowed, Refusal? refusal) = Validated(snapshot, id, value);
        if (row is not { Write: { } write } || allowed is null || s_manager is not { } manager)
            return (null, refusal ?? Refusal.NotAllowed);
        if (!snapshot.Loaded || !snapshot.Values.TryGetValue(id, out string? old))
            return (null, Refusal.NotAllowed);
        if (!string.Equals(old, allowed, StringComparison.Ordinal))
        {
            write(manager, allowed);
            Remember(id, allowed);
        }

        return (new Change(old, allowed, row.Label(old), row.Label(allowed)), null);
    }

    /// <summary>Open / Show in Settings: the Settings window on <paramref name="location"/>'s page, its row revealed (the
    /// handlers of <see cref="RevealRequested"/>), in the click's frame.</summary>
    internal static void Reveal(Location location) => RevealRequested?.Invoke(location);

    /// <summary>The snapshot with <paramref name="id"/> at <paramref name="value"/> (the write just queued), swapped in
    /// without the workers' gate, then <see cref="Changed"/>. A reload already running may put the old value back until
    /// the write's own reload.</summary>
    private static void Remember(string id, string value)
    {
        Snapshot old, updated;
        do
        {
            old = Volatile.Read(ref s_snapshot);
            var values = new Dictionary<string, string>(old.Values, StringComparer.Ordinal) { [id] = value };
            updated = old with { Revision = Interlocked.Increment(ref s_revision), Values = values };
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref s_snapshot, updated, old), old));

        Changed?.Invoke();
    }

    /// <summary>The changeable row and the allowed value of a <c>propose_setting_change</c> for <paramref name="id"/> and
    /// <paramref name="value"/>, decoded as the model's call is (<see cref="AISettingsTools.Decode"/>); else why
    /// not.</summary>
    private static (Row? Row, string? Value, Refusal? Refusal) Validated(Snapshot snapshot, string id, string value)
    {
        // A saved card's font proposal: the fonts listed, then Changed draws it again.
        if (string.Equals(id, TerminalFontId, StringComparison.Ordinal))
            _ = FontsListed.Value;
        string json = JsonSerializer.Serialize(new Dictionary<string, string> { ["setting"] = id, ["value"] = value });
        (AISettingsTools.Request? request, _) = AISettingsTools.Decode(
            new AIToolCall("apply", "propose_setting_change", json), snapshot.Descriptors);
        return request switch
        {
            AISettingsTools.Request.Propose propose when snapshot.RowOf(propose.Row.Id) is { Write: not null } row =>
                row.Canonical is { } canonical
                    ? canonical(propose.Value) is { } kept ? (row, kept, null) : (null, null, Refusal.NotAllowed)
                    : (row, propose.Value, null),
            AISettingsTools.Request.Locked => (null, null, Refusal.Locked),
            _ => (null, null, Refusal.NotAllowed),
        };
    }

    // MARK: Rows

    /// <summary>Every row, in the pages' order (General, Appearance, AI, Terminal, then the locked pages); the provider
    /// rows point at <paramref name="provider"/>'s group, the terminal font offers <paramref name="fonts"/>.</summary>
    private static List<Row> Build(AIProvider provider, IReadOnlyList<string> fonts)
    {
        List<Row> rows =
        [
            // General
            Locked("default_profile", "Default Profile", General, "New tabs", "Default profile"),
            Choice("pull", "Pull", General, "Pull and fetch", "Pull", PrefKey.PullMode,
                [.. GeneralFetchPane.PullModes.Select(mode => mode.Value)], GeneralFetchPane.PullTitle,
                read: preferences => Known(GeneralFetchPane.PullModes, preferences.Get<string>(PrefKey.PullMode))),
            Choice("uncommitted_changes", "Uncommitted Changes", General, "Pull and fetch", "Uncommitted changes",
                PrefKey.AutoStash, [.. GeneralFetchPane.AutoStashModes.Select(mode => mode.Value)],
                value => Title(GeneralFetchPane.AutoStashModes, value),
                read: preferences => Known(GeneralFetchPane.AutoStashModes, preferences.Get<string>(PrefKey.AutoStash))),
            IntChoice("fetch_automatically", "Fetch Automatically", General, "Pull and fetch", "Fetch automatically",
                PrefKey.AutoFetchMinutes, GeneralFetchPane.Intervals,
                minutes => minutes == 0 ? "Off" : $"{minutes} min"),
            Toggle("prune_on_fetch", "Prune on Fetch", General, "Pull and fetch", "Prune on fetch",
                PrefKey.PruneOnFetch),
            Toggle("update_submodules_automatically", "Update Submodules Automatically", General, "Pull and fetch",
                "Update submodules automatically", PrefKey.AutoUpdateSubmodules),
            // As the page reads it: anything but "errors" is All (ToastLevel.current).
            Choice("operation_toasts", "Operation Toasts", General, "Notifications", "Operation toasts",
                PrefKey.ToastLevel, [.. GeneralFetchPane.ToastLevels.Select(level => level.Value)],
                value => GeneralFetchPane.ToastLevels.Where(
                        level => string.Equals(level.Value, value, StringComparison.Ordinal))
                    .Select(level => level.Title).FirstOrDefault() ?? value,
                read: preferences => string.Equals(
                    preferences.Get<string>(PrefKey.ToastLevel), "errors", StringComparison.Ordinal)
                    ? "errors"
                    : "all"),
            Locked("external_merge_tool", "External Merge Tool", General, "Merge tool", "External merge tool"),
            Locked("git_executable", "Git Executable", General, "Git", "Git executable"),

            // Appearance (each read as the page shows it: an unknown stored value reads as what the app draws)
            Choice("tab_position", "Tab Position", Appearance, "Tabs", "Tab position", PrefKey.TabPosition,
                [.. AppearancePane.TabPositionOptions.Select(position => position.Value)],
                value => Title(AppearancePane.TabPositionOptions, value),
                read: preferences => Known(AppearancePane.TabPositionOptions, preferences.Get<string>(PrefKey.TabPosition)),
                write: (manager, value) => manager.SetTabPosition(
                    value == "left" ? Shell.Tabs.TabPosition.Left : Shell.Tabs.TabPosition.Top)),
            DefaultTabIcon(),
            Choice("default_icon_color", "Default Icon Color", Appearance, "Tabs", "Default icon color",
                PrefKey.DefaultTabIconColor, [.. AppearancePane.IconColors.Select(color => color.Value)],
                value => Title(AppearancePane.IconColors, value),
                read: preferences => AppearancePane.IconColorName(preferences.Get<int>(PrefKey.DefaultTabIconColor)),
                write: (manager, value) =>
                    _ = manager.SetPreference(PrefKey.DefaultTabIconColor, AppearancePane.IconColorIndex(value))),
            Choice("panel_layout", "Layout", Appearance, "Panels", "Layout", PrefKey.LayoutPreset,
                [.. AppearancePane.Layouts.Select(layout => layout.Value)], value => Title(AppearancePane.Layouts, value),
                read: preferences => LayoutPreset.Resolve(preferences.Get<string>(PrefKey.LayoutPreset)).RawValue,
                write: (manager, value) =>
                {
                    LayoutPreset preset = LayoutPreset.Resolve(value);
                    if (preset != manager.CurrentLayoutPreset)
                        manager.SetLayoutPreset(preset);
                }),
            Toggle("card_borders", "Card Borders", Appearance, "Panels", "Card borders", PrefKey.CardBorders),
            // An unknown stored mode reads as Generated, as the page shows it.
            Choice("commit_avatars", "Commit Avatars", Appearance, "Avatars", "Commit avatars", PrefKey.AvatarMode,
                [.. AvatarModes.Offered.Select(AvatarModes.Name)],
                value => AppearancePane.AvatarTitle(AvatarModes.Parse(value)),
                read: preferences => AvatarModes.Name(AvatarModes.Parse(preferences.Get<string>(PrefKey.AvatarMode))),
                write: (manager, value) => manager.SetAvatarMode(value)),
            // A format set by hand reads as itself but is not offered.
            Choice("date_format", "Date Format", Appearance, "Commit list", "Date format", PrefKey.DateFormat,
                AppearancePane.DateFormats, AppearancePane.DateSample,
                write: (manager, value) => manager.SetDateFormat(value)),
            Choice("row_height", "Row Height", Appearance, "Commit list", "Row height", PrefKey.RowDensity,
                [.. AppearancePane.RowDensities.Select(density => density.Value)],
                value => Title(AppearancePane.RowDensities, value),
                read: preferences => Known(AppearancePane.RowDensities, preferences.Get<string>(PrefKey.RowDensity), 1),
                write: (manager, value) => manager.SetRowDensity(value)),
            Choice("text_size", "Text Size", Appearance, "Commit list", "Text size", PrefKey.TextSize,
                [.. AppearancePane.TextSizes.Select(size => size.Value)], value => Title(AppearancePane.TextSizes, value),
                read: preferences => Known(AppearancePane.TextSizes, preferences.Get<string>(PrefKey.TextSize), 1)),
            Choice("commit_order", "Commit Order", Appearance, "Commit list", "Commit order", PrefKey.CommitOrder,
                [.. AppearancePane.CommitOrders.Select(order => order.Value)],
                value => Title(AppearancePane.CommitOrders, value),
                read: preferences => Known(AppearancePane.CommitOrders, preferences.Get<string>(PrefKey.CommitOrder))),
            Choice("lane_colors", "Lane Colors", Appearance, "Commit list", "Lane colors", PrefKey.LaneColors,
                [.. AppearancePane.LaneColorOptions.Select(colors => colors.Value)],
                value => Title(AppearancePane.LaneColorOptions, value),
                read: preferences => Known(AppearancePane.LaneColorOptions, preferences.Get<string>(PrefKey.LaneColors)),
                write: (manager, value) => manager.SetLaneColors(value)),
            Toggle("fade_other_worktrees", "Fade Other Worktrees", Appearance, "Commit list", "Fade other worktrees",
                PrefKey.GraphFadeOtherWorktrees, (manager, on) => manager.SetFadeOtherWorktrees(on)),
            Column("commit_message_column", "Commit Message Column", "Commit message", PrefKey.GraphShowMessage,
                Graph.GraphColumn.Message),
            Column("author_column", "Author Column", "Author", PrefKey.GraphShowAuthor, Graph.GraphColumn.Author),
            Column("time_column", "Time Column", "Time", PrefKey.GraphShowDate, Graph.GraphColumn.Date),
            Choice("file_list_layout", "File List Layout", Appearance, "File lists", "Layout", PrefKey.FileListMode,
                [.. AppearancePane.FileListModes.Select(mode => mode.Value)],
                value => Title(AppearancePane.FileListModes, value),
                read: preferences => Known(AppearancePane.FileListModes, preferences.Get<string>(PrefKey.FileListMode))),
            Toggle("file_sizes", "File Sizes", Appearance, "File lists", "File sizes", PrefKey.ShowFileSizes),
            Choice("commit_box", "Commit Box", Appearance, "WIP panel", "Commit box", PrefKey.CommitBoxPosition,
                [.. AppearancePane.CommitBoxPositions.Select(position => position.Value)],
                value => Title(AppearancePane.CommitBoxPositions, value),
                read: preferences =>
                    Known(AppearancePane.CommitBoxPositions, preferences.Get<string>(PrefKey.CommitBoxPosition), 1)),
            Choice("staged_card", "Staged Card", Appearance, "WIP panel", "Staged", PrefKey.StagedPosition,
                [.. AppearancePane.StagedPositions.Select(position => position.Value)],
                value => Title(AppearancePane.StagedPositions, value),
                read: preferences =>
                    Known(AppearancePane.StagedPositions, preferences.Get<string>(PrefKey.StagedPosition), 1)),
            Choice("diff_default_view", "Diff Default View", Appearance, "Diff", "Default view", PrefKey.DiffDefaultMode,
                [.. AppearancePane.DiffViews.Select(mode => mode.Value)], value => Title(AppearancePane.DiffViews, value),
                read: preferences => DiffModes.Name(DiffModes.Parse(preferences.Get<string>(PrefKey.DiffDefaultMode)))),
            Toggle("ignore_whitespace", "Ignore Whitespace", Appearance, "Diff", "Ignore whitespace",
                PrefKey.DiffIgnoreWhitespace),
            DoubleChoice("code_font_size", "Code Font Size", Appearance, "Diff", "Code font size", PrefKey.CodeFontSize,
                AppearancePane.CodeFontSizes),
            Toggle("wrap_long_lines", "Wrap Long Lines", Appearance, "Diff", "Wrap long lines", PrefKey.DiffWrapLines),

            // AI
            Toggle("show_ai_features", "Show AI Features", AI, null, "Show AI features", PrefKey.AiShowFeatures,
                (_, on) => AISetup.Shared.SetShowFeatures(on)),
            Locked("active_provider", "Active Provider", AI, "Provider", "Active provider"),
            ProviderRow("base_url", "Base URL", "Base URL", provider),
            ProviderRow("api_key", "API Key", "API key", provider),
            ProviderRow("model", "Model", "Model", provider),
            Language("explanations_language", "Explanations Language", "Explanations", PrefKey.AiResponseLanguage),
            Language("commit_messages_language", "Commit Messages Language", "Commit messages",
                PrefKey.AiCommitLanguage),
            Toggle("summary_only", "Summary-Only Commit Messages", AI, "Commit messages", "Summary only",
                PrefKey.AiCommitSummaryOnly),
            Locked("commit_messages_instructions", "Commit Message Custom Instructions", AI, "Commit messages",
                "Custom instructions"),
            Locked("explanations_instructions", "Explanation Custom Instructions", AI, "Explanations",
                "Custom instructions"),
            Locked("read_repository", "Repository Reading in Chat", AI, "Chat", "Let the chat read the repository"),
            IntChoice("catch_up_warning", "Catch Up Warning", AI, "Chat", "Catch Up warning above",
                PrefKey.AiCatchUpWarnTokens, AIPane.OfferedCatchUpWarnTokens, tokens => $"{tokens / 1_000}k tokens"),
            Locked("conflict_resolution_instructions", "Conflict Resolution Custom Instructions", AI,
                "Conflict resolution", "Custom instructions"),
            Locked("pull_requests_instructions", "Pull Request Custom Instructions", AI, "Pull requests",
                "Custom instructions"),

            // Terminal
            Choice(TerminalFontId, "Terminal Font", Terminal, "Display", "Font", PrefKey.TerminalFontName,
                ["", .. fonts], name => name.Length == 0 ? TerminalPane.DefaultFontTitle : name),
            DoubleChoice("terminal_font_size", "Terminal Font Size", Terminal, "Display", "Font size",
                PrefKey.TerminalFontSize, TerminalPane.OfferedSizes),
            // As the page reads it: an unknown cursor is Block.
            Choice("terminal_cursor", "Terminal Cursor", Terminal, "Display", "Cursor", PrefKey.TerminalCursor,
                [.. TerminalPane.Cursors.Select(cursor => cursor.Value)],
                value => TerminalPane.Cursors.Where(cursor => string.Equals(cursor.Value, value, StringComparison.Ordinal))
                    .Select(cursor => cursor.Title).FirstOrDefault() ?? value,
                read: preferences =>
                {
                    string stored = preferences.Get<string>(PrefKey.TerminalCursor);
                    return TerminalPane.Cursors.Any(cursor => string.Equals(cursor.Value, stored, StringComparison.Ordinal))
                        ? stored
                        : "block";
                }),
            IntChoice("terminal_scrollback", "Terminal Scrollback", Terminal, "Display", "Scrollback",
                PrefKey.TerminalScrollback, TerminalPane.OfferedScrollbacks,
                lines => lines.ToString("N0", CultureInfo.CurrentCulture) + " lines"),
            Toggle("terminal_bold_text", "Terminal Bold Text", Terminal, "Display", "Bold text", PrefKey.TerminalBoldText),
            Toggle("open_terminal_with_each_new_tab", "Open Terminal with Each New Tab", Terminal, "New tabs",
                "Open terminal with each new tab", PrefKey.TerminalOpenWithNewTab),
            Locked("terminal_shell", "Terminal Shell", Terminal, "Shell", "Shell"),

            // Whole pages
            Locked("profiles", "Profiles", Profiles, "Profiles", null),
            Locked("ssh", "SSH", Ssh, "SSH", null),
            Locked("integrations", "Integrations", Integrations, "Accounts", null),
            // Windows only: the Mac's catalog has no Keyboard Shortcuts row. Open in Settings only, no chat edits.
            Locked("keyboard_shortcuts", "Keyboard Shortcuts", Shortcuts, null, null),
        ];
        Debug.Assert(rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() == rows.Count,
            "AISettingsCatalog: an id is used twice");
        return rows;
    }

    // MARK: Row builders

    /// <summary>"AI › Chat › Catch Up warning above": the page, then the group and the row when they have a title; the
    /// row's tag is its id when it has a title (else the page or the group is revealed).</summary>
    private static Location Place(string id, Pane pane, string? group, string? title) =>
        new(pane.Id, title is null ? null : id,
            string.Join(" › ", new[] { pane.Title, group, title }.OfType<string>()), group);

    private static Row Locked(string id, string title, Pane pane, string? group, string? rowTitle)
    {
        Location location = Place(id, pane, group, rowTitle);
        return new Row(AISettingDescriptor.LockedRow(id, title, location.Path), location, null, null);
    }

    /// <summary>A switch stored as a bool under <paramref name="key"/>: "on" / "off"; <paramref name="write"/> replaces
    /// the plain write.</summary>
    private static Row Toggle(string id, string title, Pane pane, string? group, string rowTitle, PrefKey key,
        Action<WindowManager, bool>? write = null)
    {
        Location location = Place(id, pane, group, rowTitle);
        return new Row(
            new AISettingDescriptor(id, title, location.Path, new AISettingDescriptor.SettingKind.Toggle()), location,
            preferences => preferences.Get<bool>(key) ? "on" : "off",
            (manager, value) =>
            {
                bool on = string.Equals(value, "on", StringComparison.Ordinal);
                if (write is not null)
                    write(manager, on);
                else
                    _ = manager.SetPreference(key, on);
            },
            value => string.Equals(value, "on", StringComparison.Ordinal) ? "On" : "Off");
    }

    /// <summary>A choice of <paramref name="values"/>, stored as a string under <paramref name="key"/> unless
    /// <paramref name="read"/> / <paramref name="write"/> replace the plain read and write.</summary>
    private static Row Choice(string id, string title, Pane pane, string? group, string rowTitle, PrefKey key,
        IReadOnlyList<string> values, Func<string, string> label, Func<Preferences, string>? read = null,
        Action<WindowManager, string>? write = null)
    {
        Location location = Place(id, pane, group, rowTitle);
        var kind = new AISettingDescriptor.SettingKind.Choice(
            [.. values.Select(value => new AISettingOption(value, label(value)))]);
        return new Row(
            new AISettingDescriptor(id, title, location.Path, kind), location,
            read ?? (preferences => preferences.Get<string>(key)),
            write ?? ((manager, value) => _ = manager.SetPreference(key, value)),
            label);
    }

    /// <summary>A choice of whole numbers, stored as an int; a stored number not offered reads as itself (its card
    /// can't be applied to it, only from it).</summary>
    private static Row IntChoice(string id, string title, Pane pane, string group, string rowTitle, PrefKey key,
        IReadOnlyList<int> values, Func<int, string> label) =>
        Choice(id, title, pane, group, rowTitle, key,
            [.. values.Select(value => value.ToString(CultureInfo.InvariantCulture))],
            value => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                ? label(number)
                : value,
            read: preferences => preferences.Get<int>(key).ToString(CultureInfo.InvariantCulture),
            write: (manager, value) =>
            {
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                    _ = manager.SetPreference(key, number);
            });

    /// <summary>A choice of point sizes, stored as a double, named "12 pt"; a stored size not offered reads as itself
    /// (as <see cref="IntChoice"/>).</summary>
    private static Row DoubleChoice(string id, string title, Pane pane, string group, string rowTitle, PrefKey key,
        IReadOnlyList<double> values) =>
        Choice(id, title, pane, group, rowTitle, key, [.. values.Select(Number)], value => value + " pt",
            read: preferences => Number(preferences.Get<double>(key)),
            write: (manager, value) =>
            {
                if (double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double size))
                    _ = manager.SetPreference(key, size);
            });

    /// <summary>"12" for 12.0, "12.5" for 12.5: culture-free, so a read matches its option.</summary>
    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Settings › AI › Language: a fixed list; an unknown stored value reads as English, as the page shows
    /// it.</summary>
    private static Row Language(string id, string title, string rowTitle, PrefKey key)
    {
        AIResponseLanguage[] all = Enum.GetValues<AIResponseLanguage>();
        return Choice(id, title, AI, "Language", rowTitle, key, [.. all.Select(language => language.RawValue)],
            value => all.Where(language => string.Equals(language.RawValue, value, StringComparison.Ordinal))
                .Select(language => language.DisplayName).FirstOrDefault() ?? value,
            read: preferences =>
            {
                string stored = preferences.Get<string>(key);
                return all.Any(language => string.Equals(language.RawValue, stored, StringComparison.Ordinal))
                    ? stored
                    : AIResponseLanguage.English.RawValue;
            });
    }

    /// <summary><paramref name="stored"/> when <paramref name="options"/> has it, else the option at
    /// <paramref name="fallback"/> (what the app draws for an unknown value).</summary>
    private static string Known(IReadOnlyList<(string Value, string Title)> options, string? stored, int fallback = 0) =>
        options.Any(option => string.Equals(option.Value, stored, StringComparison.Ordinal))
            ? stored!
            : options[fallback].Value;

    /// <summary>The title of <paramref name="value"/> in <paramref name="options"/>; the value itself when it has
    /// none.</summary>
    private static string Title(IReadOnlyList<(string Value, string Title)> options, string value) =>
        options.Where(option => string.Equals(option.Value, value, StringComparison.Ordinal))
            .Select(option => option.Title).FirstOrDefault() ?? value;

    /// <summary>Settings › Appearance › Graph columns: a switch written through WindowManager.SetGraphColumns, so every
    /// graph shows or hides the column at once.</summary>
    private static Row Column(string id, string title, string rowTitle, PrefKey key, Graph.GraphColumn column) =>
        Toggle(id, title, Appearance, "Graph columns", rowTitle, key,
            (manager, on) => manager.SetGraphColumns(manager.GraphColumns.Showing(column, on)));

    /// <summary>One emoji, or "" for the book (AppearanceSettings' defaultTabIcon). An uploaded image is never
    /// offered: its read is "image", which no proposal can write; a proposal that is not one emoji already (text, two
    /// emojis, an image reference) is refused.</summary>
    private static Row DefaultTabIcon()
    {
        const string image = "image";
        Location location = Place("default_tab_icon", Appearance, "Tabs", "Default tab icon");
        return new Row(
            new AISettingDescriptor("default_tab_icon", "Default Tab Icon", location.Path,
                new AISettingDescriptor.SettingKind.Text(16)), location,
            preferences =>
            {
                string stored = preferences.Get<string>(PrefKey.DefaultTabEmoji);
                return CustomIcon.IsRef(stored) ? image : stored;
            },
            (manager, value) => _ = manager.SetPreference(PrefKey.DefaultTabEmoji, value),
            value => value.Length == 0 ? "None" : value == image ? "Image" : value,
            value => value.Length == 0 ? ""
                : !CustomIcon.IsRef(value) && TabEmoji.Normalized(value) is { } emoji
                  && string.Equals(emoji, value.Trim(), StringComparison.Ordinal) ? emoji : null);
    }

    /// <summary>A row of the active provider's group (named after it), locked: a provider without that row (Base URL
    /// is the custom server's only) points at its group.</summary>
    private static Row ProviderRow(string id, string title, string rowTitle, AIProvider provider)
    {
        bool hasRow = !string.Equals(id, "base_url", StringComparison.Ordinal) || provider == AIProvider.Custom;
        return Locked(id, title, AI, provider.DisplayName, hasRow ? rowTitle : null);
    }
}
