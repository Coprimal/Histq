// Ported from ShortcutStore.swift at d4ecc67: the app side of the keyboard shortcut registry, the user's overrides from
// PrefKey.KeyboardShortcuts. The AppKit menu and event mappings are not ported: Accelerators maps the key events, the
// menus read Display and Help.
using Histq.Core;
using Microsoft.UI.Dispatching;

namespace Histq.App.Shell;

/// <summary>
/// The app's one set of keyboard shortcuts (owned by <see cref="WindowManager.Shortcuts"/>): the defaults until the
/// stored overrides are read, off the UI thread, at launch. Their load drops what <see cref="ShortcutBindings"/> drops
/// (unknown ids, In Context overrides, malformed combos and those its <c>Refusal</c> refuses: a hand-edited reserved or
/// bare menu key never runs). A change goes through <see cref="Set"/>, <see cref="Clear"/>, <see cref="Reset"/> or
/// <see cref="ResetAll"/>: the bindings change and <see cref="Changed"/> is raised in the call (a change made before the
/// read is applied over it once it is in, so no stored override is lost), then the overrides are written on the write
/// worker (<see cref="WindowManager.SetPreference"/>). Every window runs on the app's one UI thread, so
/// <see cref="Changed"/> is raised there once for all of them. UI thread.
/// </summary>
internal sealed class ShortcutStore
{
    private readonly WindowManager _manager;

    /// <summary>The changes made before the stored overrides were read, applied over them once they are; null
    /// after.</summary>
    private List<Action>? _early = [];

    private readonly TaskCompletionSource _loaded = new();

    internal ShortcutStore(WindowManager manager, DispatcherQueue dispatcher)
    {
        _manager = manager;
        Preferences preferences = manager.Preferences;
        _ = Task.Run(() =>
        {
            ShortcutBindings? loaded = null;
            try
            {
                loaded = new ShortcutBindings(
                    preferences.Get<Dictionary<string, string[]>>(PrefKey.KeyboardShortcuts));
            }
            catch (Exception error)
            {
                CrashLog.Recovered("ShortcutStore (stored shortcuts not read)", error);
            }

            dispatcher.TryEnqueue(() =>
            {
                List<Action> early = _early ?? [];
                _early = null;
                if (loaded is not null)
                    Bindings = loaded;
                _loaded.TrySetResult();
                Changed?.Invoke();
                foreach (Action change in early)
                    Change(change);
            });
        });
    }

    /// <summary>Ends once the stored overrides were read (or failed to read: the defaults stay) and applied, on the UI
    /// thread (QA probes wait for it).</summary>
    internal Task Loaded => _loaded.Task;

    /// <summary>The keys every command has now. Read only: change them through this store.</summary>
    internal ShortcutBindings Bindings { get; private set; } = new();

    /// <summary>The keys changed (read at launch, or a change): menus and tooltips show them again. UI thread.</summary>
    internal event Action? Changed;

    /// <summary>The command's keys: the first is the one shown, the rest are hidden alternates.</summary>
    internal IReadOnlyList<KeyCombo> Combos(ShortcutCommand command) => Bindings.Combos(command);

    /// <summary>The shown key ("Ctrl+Shift+N"); null when the command has none.</summary>
    internal string? Display(ShortcutCommand command) =>
        Combos(command) is [var first, ..] ? first.Display : null;

    /// <summary>A tooltip with the key ("Fetch all remotes (Ctrl+L)"), or just the title when the command has
    /// none.</summary>
    internal string Help(string title, ShortcutCommand command) =>
        Display(command) is { } key ? $"{title} ({key})" : title;

    internal void Set(ShortcutCommand command, IReadOnlyList<KeyCombo> combos) =>
        Change(() => Bindings.Set(command, combos));

    internal void Clear(ShortcutCommand command) => Change(() => Bindings.Clear(command));

    internal void Reset(ShortcutCommand command) => Change(() => Bindings.Reset(command));

    internal void ResetAll() => Change(() => Bindings.ResetAll());

    /// <summary>Applies <paramref name="change"/> (kept for later before the read is in), tells <see cref="Changed"/>,
    /// then writes a copy of the overrides (an empty object when there are none: Preferences has no remove).</summary>
    private void Change(Action change)
    {
        if (_early is { } early)
        {
            early.Add(change);
            return;
        }

        change();
        Changed?.Invoke();
        Dictionary<string, string[]> stored = Bindings.Overrides.ToDictionary(
            entry => entry.Key, entry => entry.Value.ToArray(), StringComparer.Ordinal);
        _ = _manager.SetPreference(PrefKey.KeyboardShortcuts, stored);
    }
}
