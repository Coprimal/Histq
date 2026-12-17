// Tests for the first-run gate: onboarding shows only on a truly empty state (a Welcome-only session counts as
// empty), an existing user (a recent repo or workspace, a saved repo tab, archived or in a closed group too, a saved
// workspace layout) is marked done silently, a state-dir launch or one with repo paths stays as it is, and the forcing
// flag shows it whatever the state. Ported from OnboardingGateTests.swift at dc864cb.
namespace Histq.Core.Tests;

public sealed class OnboardingGateTests
{
    [Fact]
    public void EmptyStateShows() => Assert.Equal(OnboardingGate.Decision.Show, Decide());

    [Fact]
    public void AWelcomeOnlySessionShows() =>
        Assert.Equal(OnboardingGate.Decision.Show, Decide(session: Session(new SavedTab())));

    [Fact]
    public void ASessionTabWithAPathMarksDone() =>
        Assert.Equal(OnboardingGate.Decision.MarkDone, Decide(session: Session(new SavedTab("C:/repo"))));

    [Fact]
    public void AnArchivedTabMarksDone() =>
        Assert.Equal(
            OnboardingGate.Decision.MarkDone,
            Decide(session: Session(new SavedTab(), new SavedTab("C:/repo", Archived: true))));

    [Fact]
    public void ATabInAClosedGroupMarksDone()
    {
        var closed = new SavedClosedTabGroup(Guid.NewGuid(), Color: 0, Tabs: [new SavedTab("C:/repo")]);
        var session = new SavedSession([Window([new SavedTab()]) with { ClosedTabGroups = [closed] }]);

        Assert.Equal(OnboardingGate.Decision.MarkDone, Decide(session: session));
    }

    [Fact]
    public void ARecentRepoMarksDone() => Assert.Equal(OnboardingGate.Decision.MarkDone, Decide(recentRepos: 1));

    [Fact]
    public void ARecentWorkspaceMarksDone() =>
        Assert.Equal(OnboardingGate.Decision.MarkDone, Decide(recentWorkspaces: 1));

    [Fact]
    public void ASessionWithOnlyWorkspacesMarksDone()
    {
        var session = new SavedSession([], [new WorkspaceLayout("C:/work.histqws", Open: true, Windows: [])]);

        Assert.Equal(OnboardingGate.Decision.MarkDone, Decide(session: session));
    }

    [Fact]
    public void StateDirModeStays() => Assert.Equal(OnboardingGate.Decision.Stay, Decide(stateDirMode: true));

    [Fact]
    public void ALaunchWithPathsStays() =>
        Assert.Equal(OnboardingGate.Decision.Stay, Decide(launchedWithPaths: true));

    [Fact]
    public void DoneAndNotForcedStays() => Assert.Equal(OnboardingGate.Decision.Stay, Decide(done: true));

    [Fact]
    public void ForcedShowsEvenWhenDoneWithARecentRepo() =>
        Assert.Equal(OnboardingGate.Decision.Show, Decide(done: true, recentRepos: 1, forced: true));

    private static OnboardingGate.Decision Decide(
        bool done = false, int recentRepos = 0, int recentWorkspaces = 0, SavedSession? session = null,
        bool stateDirMode = false, bool launchedWithPaths = false, bool forced = false) =>
        OnboardingGate.Decide(done, recentRepos, recentWorkspaces, session, stateDirMode, launchedWithPaths, forced);

    private static SavedSession Session(params SavedTab[] tabs) => new([Window(tabs)]);

    private static SavedWindow Window(IReadOnlyList<SavedTab> tabs) =>
        new(0, 0, 1200, 800, Group: 0, TabIndex: 0, IsSelectedInGroup: true, Tabs: tabs);
}
