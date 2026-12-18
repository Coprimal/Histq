// Decides at launch whether onboarding shows by itself: only on a truly empty state (no recent repos or workspaces, no
// saved repo tab, no saved workspace layout). An existing user is marked done silently, and QA launches (a state dir
// or repo paths on the command line) never show it nor mark it done. Pure: no I/O.
// Ported from OnboardingGate.swift at dc864cb.
namespace Histq.Core;

/// <summary>The first-run gate: what the launch does with onboarding.</summary>
public static class OnboardingGate
{
    /// <summary>What the launch does with onboarding.</summary>
    public enum Decision
    {
        /// <summary>Show onboarding.</summary>
        Show,

        /// <summary>An existing user: record onboarding as done without showing it.</summary>
        MarkDone,

        /// <summary>Leave everything as it is.</summary>
        Stay,
    }

    /// <summary>The decision from the launch's state.</summary>
    /// <param name="done">Onboarding was already done (<see cref="PrefKey.OnboardingDone"/>).</param>
    /// <param name="recentRepos">How many recent repos the Welcome page lists.</param>
    /// <param name="recentWorkspaces">How many recent workspaces there are.</param>
    /// <param name="session">The saved session; null when there is none.</param>
    /// <param name="stateDirMode">A launch with its own state dir.</param>
    /// <param name="launchedWithPaths">A launch with repo paths on its command line.</param>
    /// <param name="forced">The launch flag that asks for onboarding.</param>
    public static Decision Decide(
        bool done, int recentRepos, int recentWorkspaces, SavedSession? session, bool stateDirMode,
        bool launchedWithPaths, bool forced)
    {
        if (forced)
        {
            return Decision.Show;
        }

        if (done || stateDirMode || launchedWithPaths)
        {
            return Decision.Stay;
        }

        if (recentRepos > 0 || recentWorkspaces > 0 || (session is not null && HasUserState(session)))
        {
            return Decision.MarkDone;
        }

        return Decision.Show;
    }

    /// <summary>
    /// Whether the session holds something only a user makes: a repo tab (open, archived or in a closed group; Welcome
    /// tabs have no path) or a saved workspace layout. Demo tabs never count: the saved model has no demo flag, so the
    /// gate relies on a demo tab never being written to the session.
    /// </summary>
    internal static bool HasUserState(SavedSession session)
    {
        if (session.Workspaces is { Count: > 0 })
        {
            return true;
        }

        // Archived tabs are in Tabs (SavedTab.Archived), so they count with the open ones.
        return session.Windows.Any(window =>
            window.Tabs.Concat(window.ClosedTabGroups?.SelectMany(group => group.Tabs) ?? [])
                .Any(tab => tab.Path is not null));
    }
}
