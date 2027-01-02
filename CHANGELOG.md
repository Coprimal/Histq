# Changelog

All notable changes to Histq are listed here. `scripts/publish-release.sh` uses the `## [X.Y.Z]` section of the version being released as the GitHub Release notes.

## [Unreleased]

### Added
- Copy Worktree Name in a worktree's right-click menu.

### Changed
- A remote URL with a character outside ASCII in its user name, such as `https://jürgen@github.com/o/r`, is no longer matched to a code host, as on Windows. Written percent-encoded in an `https://` or `ssh://` URL, `j%C3%BCrgen`, it works.

### Fixed
- Checking out a branch, a commit or the files of one, creating a branch and checking it out, resetting, and taking back a Stash & Rebase that conflicts now work with git older than 2.44, such as the one in older Command Line Tools of Xcode. Before, they failed with git's error. Removing a remote now also works with git older than 2.39.
- Security: applying a patch could write outside the repository through a linked folder in it. This is now refused, also for Continue and Skip of a stopped patch, and for a rebase or a pull with rebase when git's `rebase.backend` is set to `apply`.
- Undo of a discard no longer overwrites a file that changed since, such as one that was removed from the index and edited: it refuses, or leaves the file alone.
- Undo and redo of a discard also work when a file had become a folder, or a folder a file, and when a file was removed from the index but kept.
- Redo refuses when the branch it goes to has moved since, instead of going to another commit.
- An undo or redo that Histq refuses changes nothing. It is also refused when a folder on the way was replaced by a link since.
- An undo history that Histq cannot read is kept as a copy beside the new one. Before, the next operation replaced it.
- A tab opened on a folder inside a repository now also knows of the conflicts outside that folder.
- Stash & Rebase and Stash & Checkout are refused while a merge, rebase, cherry-pick, revert or patch is stopped. Before, they could lose the state of a resolved merge or abort the stopped rebase.
- When a checkout with stashed changes stops halfway, for example because a large file cannot be downloaded, the changes stay in the stash, and the error names it. They were mixed into the half-done checkout.
- Staging or unstaging a very large number of files at once no longer fails because the list is too long.
- Commit messages and the author's name keep their letters when git's `i18n.commitEncoding` or `i18n.logOutputEncoding` is not UTF-8.
- With git's `tag.gpgSign` on, creating a tag without a message shows git's error instead of opening an editor.
- When a stash ends a stopped merge whose pull had set your changes aside, Histq now names the stash that holds them.
- An interactive rebase is refused when the branch has changed since its list was read. Before, a new commit was dropped from the branch without a word.
- Interactive rebase: a commit without changes now takes its new message.
- Security: a repository from someone else could make Remove Worktree and Prune delete a worktree of another repository, or its records, through a link in its git folder. This is now refused.
- Removing a worktree is refused when another worktree, or the repository itself, is inside its folder. Before, git could delete that one with all its files.
- Removing a worktree whose folder was replaced by a link is refused. Before, git emptied the folder that the link leads to.
- Ignoring a file no longer overwrites a change that another program makes to the ignore file at the same moment: it shows an error, and you can try again.
- Fetching or pulling a remote group that contains itself is refused, and the error names the group. Before, git started more and more processes and never ended.
- Staging, committing and other actions no longer wait while Histq lists the tags of a remote, for example after a fetch.
- Pulling a branch that has the same name as a tag now signs in with the account of your profile. Before, the pull could fail to sign in.
- The files of an Azure DevOps pull request also show when the repository's `.gitmodules` file is damaged.
- Security: a submodule URL that git or ssh would take for an option or a command is refused, also when it comes with the repository.
- Security: adding, removing or changing a submodule is refused when the repository's `.gitmodules` file is a link. Before, git changed the file that the link leads to.
- Security: a submodule whose `.git` leads to the repository around it is no longer updated or synced, and its URL is not changed. Before, that could change the repository around it.
- Removing a submodule keeps its git data when another folder still uses it, such as another submodule after a branch renamed them, a linked worktree, or the old folder of a submodule that moved. Before, commits that were only there could be lost.
- Removing a submodule is refused when the names of two submodules lie inside each other or differ only in case, or when its git folder has a link in it.
- A submodule that moves to another folder on another branch can be updated after each switch.
- Updating a submodule whose folder was deleted brings it back.
- Updating a submodule that is not checked out no longer writes over files that you put in its folder. It is refused until the folder is empty.
- Removing a submodule with its changes, while `.gitmodules` has changes that are not staged, no longer empties the submodule before git refuses.
- A discard is refused, with nothing changed, when it would delete more than it says: a file in the place of a submodule, a repository in the place of a file, a change that git was told to overlook (`assume-unchanged`), or untracked files in the place of a tracked file that undo could not bring back.
- Undo of a discard also brings back untracked files that were in the place of a tracked file, and undo of a hard reset the untracked and ignored files that the reset replaced.
- A discard that failed halfway can be undone.
- Discarding all changes with the untracked files keeps files that only your changed `.gitignore` ignores. Before, they were deleted, and undo did not bring them back.
- Security: a discard is refused when the repository lists a file whose name leads out of its folder.
- Security: Apply Suggestion on a GitLab merge request is only offered when the change on screen is exactly what GitLab commits. A crafted comment could show one change and commit another. For such a suggestion Histq offers to open it on GitLab instead.
- Security: an error of a sign-in on GitHub, GitLab, Bitbucket or Azure DevOps, or of its renewal, no longer shows a code or token that the server sent back. It is masked.
- A sign-in on GitHub, GitLab, Bitbucket or Azure DevOps stops with an error when the server redirects it more than 10 times.
- Security: a crafted comment, commit message or file could add its own markup to the page of a pull request, merge request or issue, and make Histq open a connection to a server of its author's choice when you opened that page. Such text now always shows as text.
- Comments and descriptions on GitLab, Bitbucket and Azure DevOps: a task in a quote or in another list item shows its checkbox, `[x]` with no text behind it is no checkbox, text such as `[a]: b(` or the `[1]` of `^[note][1]` no longer disappears, a table cell with only `^` or an empty cell no longer merges with its neighbor, and the description of an image no longer shows the `~` of struck-through text. Other rare cases now follow GitHub Flavored Markdown too.
- The Files tab of a pull request shows all lines of a comment around its suggested change. Before, it could leave out the lines after an unclosed one, or show the suggested change twice when the comment had Windows line ends.

## [0.9.1] - 2026-12-29

### Changed
- Large repositories reload faster, and a large conflicted file opens two to three times as fast. The graph, commit search, diffs, patches and conflicts now come from one core that both apps share.
- The conflict editor finds the same conflicts as the Windows app, closer to git's own: in a few files it now shows a conflict that it left out before, or no longer shows one that git merges by itself.

### Fixed
- Security: opening a file, a conflict or a pull request template could run a program that a downloaded repository names. The same went for the preview of a patch, and for comparing a commit with the working tree when the repository has submodules.
- Security: updating a submodule whose repository is damaged could change the repository around it.
- Security: a name or path with a quote mark followed by a combining accent could break out of the quotes in a command that Histq hands to the shell.
- Comparing a commit with the working tree no longer lists submodules that only have local changes.
- The graph says when a commit search failed, and tries it again.

## [0.9.0] - 2026-12-21

### Added
- Histq is now also available for Windows 11 (x64 and ARM64), in the same release.
- The commit card shows the co-authors named in the commit message, with their avatars.
- AI coding agents show their own logo as the avatar when they author or co-author a commit.
- The list of loaded AI models can be filtered by typing part of a name.

### Changed
- Long lines now wrap by default in the diff and the file editor.
- The commit card gives a long message more room, and Show More grows the card over the file list to read more of it.

### Fixed
- Fewer freezes: with many branches and tags (sidebar, command palette, graph reload), with very large file lists, while filtering files or typing in a conflict, and at launch.
- Diffs keep the rows on screen in place when a long diff reloads or a comment box opens, and another file opens at its top.
- Wrapped lines, including non-ASCII text, get the right row height without blocking the window.
- The conflict editor's Output keeps its text after dead keys and input method typing.
- The reaction button in a pull request description header is centered.

## [0.8.5] - 2026-12-10

### Added
- A merged pull request box has a Delete branch menu: delete the remote branch, or the remote and the local one. A Revert action is offered there too.
- A tab whose folder no longer exists shows "Repo not found" instead of an empty or broken view.

### Changed
- Tabs have a roomier icon inset and their content is vertically centered.

### Fixed
- A worktree tab opened from a tab now inherits that tab's profile.
- Copying a remote branch name from the graph no longer includes the remote prefix.

## [0.8.4] - 2026-12-02

### Added
- Settings › Keyboard Shortcuts lists every command with its key and lets you record your own; a footer button and ⌘/ open it. New commands come with default keys.

### Fixed
- Graph badge icons are sharper, redrawn on the pixel grid.
- A linked worktree's badge in the graph shows the worktree git mark instead of the pine tree.

## [0.8.3] - 2026-12-02

### Added
- The commit summary and description fields grow with what you type, over several lines, and show a countdown counter for the remaining characters.
- A new activity log button in the footer, right of the version, opens a list of the outcomes of the repository's operations.

### Fixed
- Worktree tabs of one repository share a single icon, and linked worktrees show a small worktree mark.

## [0.8.2] - 2026-12-02

### Added
- Catch Up From Here: right-click a commit (or open its detail panel) to have the AI summarize what changed since it. A sheet lets you narrow it by branches and authors before the summary goes to the AI chat; a Settings switch controls the warning shown before a large catch-up is sent.

### Changed
- AI chat answers are roomier, with softer text and clearer list rows and headings.
- Settings › AI lists the AI provider groups first.

### Fixed
- A worktree opened while an archived tab of its repository is popped out joins it beside the archive button, in one worktree box; popping an archived tab out also brings the other open tabs of its repository there (pinned or grouped ones too), and they turn back into normal tabs when it leaves.

## [0.8.1] - 2026-11-30

### Added
- A new Commit avatars style, Colored: each author's initials on a soft color of their own (Settings › Appearance › Avatars).
- The Tags tab shows where each tag lives: a cloud for tags on a remote, Local only for tags not pushed (or deleted there), a warning when a remote has the same tag on another commit, and dimmed rows with a Fetch button for tags only a remote has; filter All / Local only / Remote only, or Check Remote Tags, from the card's menu.

### Changed
- Names, paths and refs in confirmation dialogs show as colored inline code.
- The graph's badges of branches and tags that are not checked out keep their names in full white; only their fill is a little darker.
- A hovered badge in the graph's stack gets a richer color of its own instead of a white wash.
- The sidebar's hide eye sits before a row's trailing marks.
- Diverged-branch messages number the branch names.

### Fixed
- The PR badges refresh after a fetch, an auto-fetch and when the app becomes active.
- A tag's menu offers Push or Delete on the remote only where the remote lacks or has it.

## [0.8.0] - 2026-11-30

### Added
- A footer under the graph holds the hidden-branches chip and an author filter: pick an author (or right-click a commit › Filter by This Author, or the command palette's Filter by Author…) to dim every other author's commits and fade the branches without theirs; the picker searches names and emails.
- Rest the pointer on a line in the graph and it thickens: click it to show only that branch's line, with its commits and badges, and fade the rest; click it again (or press Esc) to bring the rest back.
- The AI chat can change Histq's settings: it proposes the change as an Apply card in the chat, and a setting it cannot change for you shows an Open in Settings button that jumps to its row and flashes it.
- Install and update with Homebrew: `brew install --cask coprimal/tap/histq`.

### Changed
- The reword row's Improve button floats in the editor's top-right corner of the interactive rebase.
- The AI chat's settings list opens faster: its rows are kept until a preference changes.

## [0.7.0] - 2026-11-29

### Added
- Find in file across the Diff, Split and Full file views.
- Double-click the commit message to edit it.
- Copy a file's name from its row's context menu in the file list.

### Changed
- The selected tab has a soft outer shadow, the AI chat bubble is a black and white sparkles orb, the running status spinner in the footer is tinted and its text pulses, and the graph's checked-out branch badge has a text shadow and the badge of the selected commit's branch lights up.
- Faster on big repositories, pull requests and large files (measured on test repositories): file history shows its first rows in 77 ms instead of 1.4 s on a 1M-commit repository (124 ms instead of 6.8 s without a commit-graph, 128 ms instead of 4.6 s when following renames), blame of a file changed by 5,000 commits shows its first rows in 42 ms instead of 4.5 s, and a file of a 50,000-file commit opens in 35 ms instead of 170 ms; the pull request page opens in 0.69 s instead of 1.0 s on GitLab and in 1.3 s instead of 5.6 s (GitLab) or 2.3 s (GitHub) when comments and files span many pages, GitLab, Bitbucket and Azure DevOps read 10-17 requests per open instead of 15-21, and a reply, resolve or reaction re-reads 2-4 requests instead of 21; on a 1M-commit graph, right-click menus open in under 1 ms instead of 0.9 s, shift-click selects a range in under 1 ms instead of 225 ms, opening Find no longer blocks for 31 ms, and a page scrolls in 0.6 ms instead of 7.4 ms; the editor recolours a 2 MB file in 162 ms instead of 296 ms after a key, and opening a block comment near its top no longer freezes it for 30 s (about 0.4 s now); a conflict tick takes 3 ms instead of 18 ms, and a 1 MB line draws in 6 ms instead of 625 ms (shown up to 10,000 characters with a "line truncated" mark).

## [0.6.0] - 2026-11-26

### Added
- The sidebar shows branches and tags with slashes in their names (like `feature/login`) as a folder tree.
- Hover a branch, tag or remote in the sidebar to hide it from the graph with an eye button.
- Pull a branch that is not checked out, with every pull mode.
- Searching the graph fades the lines and badges of branches that have no match.

### Changed
- The graph fades branch badges a little, except the checked-out branch, and the hidden-branches chip moved to the bottom-right corner.
- Inline code in modals is colored instead of filled, with smaller mono text and rebalanced header gaps.
- The running status in the footer uses the lifted brand blue.

### Fixed
- Push asks for the remote branch when the upstream is gone, instead of failing.
- The gap above Stashes is even when a repository has no submodules.

## [0.5.0] - 2026-11-25

### Added
- AI chat in every repository tab: the app logo sits on the bottom edge of the graph column (drag it along the edge) and opens a resizable chat card; the AI button in the toolbar opens it too. Ask follow-up questions, start a New Chat, and reopen earlier chats from the history list: chats are saved per repository.
- AI submenus with Explain and Add to AI Chat on commits (one or several selected), branches, files, working changes and pull requests, and in the command palette. Add to AI Chat puts a reference chip in the chat without sending; quick actions (Review my changes, Write release notes, Summarize this branch, What could break?) ask about the chips.
- Explain Conflict in the conflict editor, Ask AI on a failed operation's toast (sends git's output with credentials and secrets removed, without lines naming files your `.aiignore` keeps out) and Continue in Chat on the AI cards you apply from (commit messages, conflict suggestions, Suggest All, pull request descriptions), to ask more about the answer.
- Upload an image (PNG, JPEG or SVG) as a tab's icon.
- Full file mode of the diff marks added and removed lines over the scroller, so you can see where the changes are in a long file.
- The Histq logo sits at the leading edge of the toolbar's header row.
- The chat can read the repository by itself to answer: git log, show, diff, blame and grep, and a file at a commit. It reads committed revisions only, never changes anything and skips files your `.aiignore` keeps out; each read shows as a row you can expand. Settings › AI › Let the chat read the repository (on by default) turns it off.

### Changed
- The diff action panel hugs its buttons and Checkout is a round icon button.
- Explain commit and Explain working changes answer in the chat instead of a card, so you can ask follow-up questions.

### Fixed
- Shift-click on the graph selects a range within the checked-out branch's commits only.
- Copy Relative Path sits next to Copy Full Path in the file menus.
- A worktree box stays clear of the tab group line, and the selected tab's outline lines up with it.

## [0.4.0] - 2026-11-25

### Added
- Workspaces: a `.histqws` file keeps a set of windows and their tabs, manual tab groups (closed ones too), each repository's graph view (hidden, solo and pinned branches) and the profiles they use (without secrets), with repository paths stored relative to the file and from `~`, so the file and its repositories can be moved or shared together. Several workspaces can be open at once and each one saves itself as you change it. The File menu and the command palette have New Workspace, Open Workspace…, Save Workspace As…, Recent Workspaces and Close Workspace, and a workspace window shows its name in the toolbar. Window frames and collapsed groups stay on this Mac. A workspace tab whose profile is missing shows a badge and cannot commit or push until you import the profile from the file (after a sheet that lists its keys and accounts) or pick another one. A file with settings this version does not know opens read-only, and one from a newer format version is refused.
- Move Tab to Window: move a tab to another window from the tab's menu, the command palette or by dragging it onto another window. It keeps its terminal, AI run and graph view. One tab moves at a time, and not into a window where its repository is already open; a worktree box or a tab group dropped outside its window snaps back.
- Closed tab groups: Close Group now hides the group with its tabs, and a grid button before the archive button lists the window's closed groups (color, name, tab count). Click one to open it again at the end of the tabs; right-click it to open it, open it in a new window, delete it, or open it on one of its tabs. Closed groups are restored with the session.
- File editor: an Edit tab next to Diff, Split and Full file for a modified, staged or untracked text file, with line numbers, syntax colors and Find (⌘F). Edit File… in the command palette opens any tracked or untracked text file, even an unchanged one, and the Unstaged and Staged rows' menus have Edit File. Save with ⌘S or the Save button: it writes your text, keeps the file's line endings, BOM and final newline, and never stages the file; a dot on the Edit tab marks unsaved text, which switching to Diff and back keeps. ⌘Z in the editor undoes text, never a git operation. A file changed outside Histq reloads when you have not edited it, else asks Reload or Keep Mine; a file deleted on disk offers Copy Text or Close. Binary, image and non-UTF-8 files, files over 2 MB, symlinks, conflicted files (they open in the conflict editor) and commit or stash files can't be edited.
- Unsaved text in the file editor, or unsaved choices in the conflict editor, asks Save, Don't Save or Cancel before you leave the file, close its tab, its window or its workspace, or quit. Removing a worktree whose tab has unsaved text asks first too.
- Onboarding for new users: setting steps with live previews (tab position, layout, commit avatars, row height, lane colors, fade other worktrees), a git check with help for installing the Command Line Tools, your profile, GitHub sign-in and a first clone, AI with your own API key, and a spotlight tour of the main window on a small demo repository. Every step can be skipped, or all of it. It shows by itself only on a fresh install; Help › Show Onboarding…, the command palette and Settings › General start it again.
- Hosting integrations beyond GitHub: GitLab (gitlab.com and self-managed), Bitbucket Cloud, Bitbucket Data Center and Azure DevOps. Connect accounts in Settings › Integrations with a token or a sign-in (GitLab, Bitbucket Cloud and Microsoft sign-in for Azure DevOps), with several accounts per host, each repository's git credentials picked from its own host, and a GitHub Enterprise Server entry. Bitbucket Data Center support is checked against the Bitbucket Data Center 10.4 API spec, not against a live server.
- Pull request, merge request and issue pages like each host's web page, for GitHub, GitLab, Bitbucket and Azure DevOps: header with status and reload, Overview with the activity (system notes, commits by day, tasks, reviewers, reports), sidebar details, a merge box with the strategies the destination allows, and Files changed with comment threads, reactions, reply, resolve, edit and delete.
- Double-click a remote branch in the graph to fast-forward its local branch; if the two have diverged it asks what to do.
- AI Generate for the squash message in Interactive Rebase; the default summary names how many commits are squashed.
- A branch checked out in a linked worktree shows a pine tree in place of the laptop on its graph badge.
- Push the checked-out branch and open a pull request into the clicked branch, from the graph; a merge request first pushes the branch and prefills the default template.

- Rebase with uncommitted changes: Rebase … onto … asks Stash & Rebase or Cancel (or follows Settings › General › Uncommitted changes). Your changes are stashed, the branch is rebased and the changes come back; if a commit would not replay cleanly or your changes would conflict with the rebased branch, nothing is changed and the failure names the conflicted files. Untracked files stay where they are.

### Changed
- A branch badge's menu in the graph is shorter: its pull requests sit in one Create Pull Request submenu, its deletes (local, remote, both) in one Delete submenu, Copy and Save as Patch in one Patch submenu. It no longer shows Set Author Emoji, nor Interactive Rebase from Here when it cannot run. "Fast-forward the current branch to X" is gone from branch menus: Merge X into … › Fast-forward only does the same.
- Fade Other Worktrees is off by default. When it is on, selecting a row of another worktree lights only that worktree: every other one fades, the current tab's own commits and WIP row too.
- A branch checked out in another worktree shows the worktree icon on its graph badge, and keeps it when the badge is cut short. Worktrees use a folder-with-branch icon in the graph, the sidebar and the WIP panel.
- A group's menu has Delete Group, which asks first, then closes the group and its tabs as Close Group used to (⇧⌘T brings them back).
- Modals, Settings and the command palette fade in and out; loading placeholders pulse.
- Branch badge lines in the graph are thinner and fainter for branches other than the checked-out one, and ahead/behind counts stay on badges with a cut name or icons only.
- The bar above an open file is lower and holds the Diff, Split, Full file and Edit tabs, with the matching buttons on the right; the file editor gets Wrap Lines (the diff's setting). File History and Blame are no longer buttons there: open them from the file's context menu or the command palette.

### Fixed
- Pull requests that were merged show as merged: API reads no longer come from the URL cache.
- Fetching uses each remote's own host token, and an empty commit name or email in a profile no longer overrides git config.
- Loaded avatars stay out of the cache that memory pressure emptied, which looped their loads and slowed every click.
- Jumping to the first conflict when a conflicted file opens, a plus icon for untracked files in Working changes, and the emoji filling the avatar disc.

## [0.3.0] - 2026-11-21

### Added
- When an update is available, it downloads in the background and a green Update button shows in the toolbar: one click installs it and relaunches Histq. The app menu's item then reads "Install Update and Relaunch".
- "Merge X into Y" is a submenu with three choices: Fast-forward if possible, Fast-forward only, and Always create a merge commit (no fast-forward). The command palette lists each one as its own row.
- "Fast-forward the current branch to X" in a branch's menu: an undoable fast-forward-only merge, refused when the branches have diverged.
- A Submodules card in the sidebar, in repositories that have submodules: each submodule's recorded commit and state (Not initialized, Not checked out, New commits, its uncommitted changes, its branch), and a detail with the recorded and checked-out commits and the commits between.
- Submodule actions from a row's menu, the card's menu, the repository menu and the command palette: Open in New Tab, Initialize or Update, Sync URL, Stage New Pointer, Set URL…, Set Branch…, Copy, Reveal in Finder and Remove…, plus Add Submodule…, Update All and Sync All.
- A moved submodule pointer, in the working tree or in a commit, shows a card with the old and new commits and the commits between, instead of a text diff, with Open Submodule, Stage and Discard.
- Clone submodules (on by default) in the clone form clones the repository's submodules at every level after the clone.
- Settings › General › Update submodules automatically (on by default): after a checkout, pull, merge, rebase, reset, cherry-pick, revert, undo or redo, clean submodules move to the commit the repository now records. Submodules with new commits, uncommitted changes or a checked-out branch are left alone and named in a toast; a submodule that is not initialized is never cloned.
- Copy as Patch next to Save as Patch… in a commit's menu, and patches of several selected commits (adjacent or not, exported oldest first; also from the selected commits card's Patch menu), of the WIP row's Unstaged, Staged or All Changes (untracked files included), and of a single file in the WIP lists or a commit's files. Binary changes are included.
- Apply Patch… (a .patch or .diff file) and Apply Patch from Clipboard, in the repository menu, the File menu and the command palette: a preview lists the files with their +/− counts and says whether the patch applies cleanly, needs a 3-way merge or does not apply. Apply to Working Tree leaves the changes unstaged (staged after a 3-way merge, conflicts in the Conflicted card); Apply as Commits creates the commits of a patch made from commits, with their author and message, can be undone, and on a conflict shows a banner with Skip, Abort and Continue.
- Tab groups: Add Tab to New Group in a tab's menu (or Add Tabs to New Group after ⇧-clicking a range or ⌘-clicking several tabs) puts tabs in a group with a color and an optional name, shown as a chip before its tabs with a line under them. Click the chip to collapse or expand the group; Add Tab to Group and Remove from Group move tabs in and out. Groups are kept per window across launches.
- Right-click (or Control-click) a group's chip to rename it, pick one of 9 colors, open a New Tab in Group, Move Group to New Window, Close Group (⇧⌘T brings the whole group back) or Ungroup.
- Drag a tab into or out of a tab group, and drag a group by its chip to move all its tabs at once. A worktree tab moves inside its box until you drag it out, then the whole box moves.
- Archive tabs: a tab's menu has Archive This Tab, and an archive button beside the tabs (or in the footer of the vertical tabs) lists them in a searchable dropdown; opening one pops it out beside the button, and Unarchive Tab puts it back.
- The tab strip has scroll arrows and an edge fade when the tabs do not fit, and a new tab is scrolled into view.
- Settings › Appearance › Lane colors: choose between the Vivid and Gradient sets for the graph's lanes. A Row Height dropdown in the toolbar switches the graph's row height.
- A search field in the Settings header finds a setting, scrolls to it and flashes it. Settings switches and short choices are also in the command palette, and a footer tip says so.
- Delete a local branch and its upstream together when they sit at the same commit; double-clicking a branch badge checks out its ref; a branch's first push asks for the remote and the name.
- Other worktrees in the graph: their WIP row is greyed and named, double-clicking it opens its tab, an Open Worktree button sits on the selected WIP row and the Unstaged card, and their branches fade from their fork point until one of their rows is selected.
- Select several commits in the graph for a Selected commits card with a combined diff, and revert single hunks of a commit from its diff. Dragging in a diff selects its text.
- Discard all unstaged changes from the Unstaged card (Unstage All asks to confirm), copy a file's relative path from its menu, and hide the Staged card and the commit box while nothing is staged.
- Create Pull Request has its own group in the branch menu, the form closes after creating, and its branch and worktree pickers can be filtered. A new profile can be created from the Integrations profile picker. Reveal in Finder is in a local branch badge's menu.
- Merge or fast-forward the current branch into a clicked local branch from that branch's menu. The interactive rebase's squash message is split into a summary and a description.

### Changed
- The status bar under the window shows every operation while it runs, from the click on: toolbar actions, staging, commits, Edit Message, conflict saves, patch exports and GitHub pull request and issue actions, not only those started from a menu.
- Clicks react at once: a checkout shows its target branch and a "Checkout X" status in about 3 ms (was 150-200 ms); the commit box clears as soon as you click Commit (was about 200-250 ms) and gets the message back if the commit fails; a pull request opens in about 360 ms instead of 720-1000 ms, with checks and files filling in as they arrive, and opens again in about 45 ms instead of about 720 ms; merging a pull request shows it as merged at once; a pending mergeable state is asked again after about 1 s instead of 3 s; switching back to a tab no longer rereads its repository.
- Reads no longer list the repository's filter and diff drivers on every click: the list is kept while none of the config files it came from changed (40 far-apart commit clicks run 1 `git config` instead of about 240; a file click runs none instead of 2).
- Fewer git processes per action: a commit or checkout runs 32-36 git processes instead of 53-57, with one refresh instead of two, and the graph redraws sooner after a stash, rebase, fetch, pull or push (about 90-115 ms instead of 110-150 ms); clicking the WIP row again no longer reloads the open diff (12 git processes instead of 19); a hidden tab waits until it is shown to read changes made outside the app (one `git check-ignore` while it stays hidden, was 13 git processes); a tab shown again after such a change shows its WIP placeholder until the change is read, and only when a file that git does not ignore changed (build output and other ignored files leave its WIP as it was).
- Switching back to a recently shown tab (the last 4 in each window) shows it as it was, without building it again: it shows in about 30 ms instead of 45 ms, its longest frame is about 50-55 ms instead of 80 ms, and it costs about 25 MB more memory with 3 tabs. The keyboard goes to the shown tab: its open graph search, else its open diff or blame, else its graph.
- The tabs of one repository's worktrees sit together in a box, with no name and no collapse, instead of a named group.
- Every graph opens on its HEAD commit, centered, instead of the last session's commit, and a tab keeps its graph view when you switch tabs.
- Lane lines are thinner (1.5 pt), row bands fainter with a brighter selected band, Regular and Comfortable row heights are 30 and 34, and colored buttons use the accent blue and a muted red and green.
- The repository dropdown shows the folder's name, not the tab's alias.

### Fixed
- Discard on a submodule now puts it back on the recorded commit (it did nothing before).
- A hidden tab's text editors no longer take the keyboard, the Conflicted card fits its rows, and dropdown scrollbars run along the popover's right edge.

## [0.2.0] - 2026-11-18

### Added
- Settings › Appearance › Commit list › Commit order: By date (the new default) lists the graph's commits newest first across branches, each still above its parents; By branch keeps each branch's commits together, as before.
- Branch and commit context menus gain Pull entries, Create and Copy submenus, "Interactive Rebase onto" a branch, Copy Link and Save as Patch.
- The footer shows the repo path next to the sidebar toggle.
- Copy Path in a tab's right-click menu.

### Changed
- Squash and interactive rebase work with uncommitted changes: they are stashed first and put back afterwards (a squash keeps staged changes staged).
- Staging and unstaging feel instant: the file moves to the other card as soon as you click, and each stage runs fewer git commands.
- The footer's repo path and version text are brighter, and ref badges use pure white text and icons with smaller names.

### Fixed
- The WIP panel shows at once from the last known status instead of waiting for a fresh read.

## [0.1.1] - 2026-11-18

### Added
- A footer under the window with toggles for the side panels, the app version and the running status of operations.
- Settings › AI checks an API key with its provider before saving it, and shows a toast saying whether the key was accepted.

## [0.1.0] - 2026-11-18

### Added
- Commit graph of the whole history, fast even with tens of thousands of commits, with branches, tags, stashes, remotes, worktrees, and search by commit subject or hash (Cmd-F).
- Commit details panel with the commit's message, author and changed files.
- Staging of files, hunks or single lines, with unified and full-file diffs and syntax colors.
- Conflict editor: tick single lines (or a whole side) from side A and side B into the Output, or edit the Output by hand.
- Interactive rebase and squash from a sheet: reorder commits and pick, reword, edit, squash, fixup or drop them, with no editor.
- Undo and redo for local operations: commit, amend, checkout, reset, merge, rebase, cherry-pick, revert, branch create, delete and rename, and discard.
- Worktrees: add, open, remove and prune linked worktrees.
- Profiles: a per-tab identity, commit signing (GPG or SSH), SSH key and GitHub account, applied per git process without editing your `.git/config`. Histq can generate ed25519 keys and asks before it trusts a new SSH host key.
- Native macOS tabs or a vertical tab list, and the last session restored at launch.
- Command palette (Cmd-K): check out a branch, switch tabs, open settings or run any repository action from one search field.
- GitHub pull requests and issues: lists, details, reviews, merge, comments and a Create Pull Request form, with sign-in through the browser, a pasted token or the `gh` CLI's token.
- AI assistance from a cloud provider you choose (OpenAI, Anthropic, Google Gemini, xAI or an OpenAI-compatible server): commit messages, commit and change explanations, and conflict resolution suggestions.
- A terminal drawer per tab (Ctrl-`), started in the repository folder with the tab's profile.
- Automatic updates through Sparkle, and "Check for Updates…" in the Histq menu.
- Load models in Settings › AI lists the provider's models to pick from.
- A response language for AI explanations and a separate language for AI commit messages, in Settings › AI.
- A faded branch label on a selected commit that has no branch label of its own.
- Graph lanes that fold into each other as the graph column narrows, down to one column of avatars, and branch and tag labels that shrink to "…", then to an icon.
- Settings › Appearance › Graph columns, to hide the message, author or date column.
- Conflict editor: Save with unresolved conflicts asks whether to Save Output (write and stage it) or Create Conflict Chunks (write git's conflict markers, the file stays conflicted).
- Conflict editor: a save prompt when you leave the editor with unsaved choices, and Reset in the Output pane.
- Toasts at the bottom right after a push, pull, fetch, commit or other operation, saying whether it worked or failed, and what a push, pull or fetch changed (or that there was nothing to do). They close after a few seconds or with their x; Settings › General › Notifications shows all, errors only or none.
- Settings › AI › Commit messages: Summary only (Generate Message writes the summary line and keeps your description) and Custom instructions, added to the prompt and followed over its default style.
- Image files (PNG, JPEG, GIF, HEIC, WebP…) show their versions before and after the change, side by side, instead of "Binary file", for commits, staged and unstaged changes and untracked files.
- File History: every commit that changed a file, with Follow renames, from a file's context menu or the diff header's History button; a row opens the file's diff at that commit.
- Blame: who last changed each line of a file, at a commit or in the working tree, from a file's context menu or the diff header's Blame button.
- Compare two commits or branches, or a commit with the working tree, from a 2-row selection and from the branch and commit menus.
- Hide and Show a branch or tag from its menu: a hidden one leaves the graph and the sidebar list; the eye button in the Local, Remote or Tags card header lists the hidden rows dimmed, and a row's own eye shows it again.
- Solo one or more branches, so the graph shows only them and the current branch.
- Pin to Left: a pinned branch keeps the graph's leftmost lane.
- Hide Stale Branches (no commit for 90 days), from the Local and Remote cards' menus or the command palette.
- An "N hidden · Show All" chip over the graph while branches or tags are hidden or branches are soloed.
- Auto-stash: a checkout or pull with uncommitted changes asks Stash & Checkout, Carry Changes or Cancel (Stash & Pull or Cancel for a pull), with "Always do this"; Settings › General › Uncommitted changes sets Ask, Always stash or Never stash.
- When stashed changes cannot all come back, they stay in the stash and a toast names it ("Changes kept in stash 1a2b3c4"); a pull stopped on conflicts brings them back on continue or abort.
- Stash Changes in a file or folder from the WIP file menus; other staged files stay staged but are also saved in that stash.
- Apply This File from a stash's file menu, which asks first when the file has local changes.
- Undo of a Stash & Checkout whose stash held staged changes refuses, because bringing the stash back stages them again.
- Undo and redo for staging and unstaging whole files (Stage, Unstage, Stage All, Unstage All; not single lines or hunks).
- Undo and redo for stash save, drop, apply and pop: undoing a drop or a pop puts the stash back with its message.
- Undo and redo for creating and deleting local tags.
- Undo of resolving a conflicted file in the conflict editor while the merge, rebase, cherry-pick or revert is still stopped: the file's conflict comes back.
- Stacked layout (View menu, command palette or Settings › Appearance): a file diff, the conflict editor, file history, blame or a pull request opens in a pane under the graph, so the graph stays visible.
- Focus layout (Option-Cmd-F): the sidebar and detail panel hide and the graph or diff takes the whole width; Option-Cmd-F again returns to the layout used before.
- Columns layout (View menu, command palette or Settings › Appearance): a file diff opens in a 4th column beside the detail panel, so the graph and the commit details stay visible.
- Customize Toolbar (right-click the toolbar or View › Customize Toolbar…): remove, move or add back the toolbar's groups and spaces; every window follows.
- View › Reset Layout restores the default panel widths and the Stacked split; the layout stays.
- Settings › Appearance can put the commit box on top, Staged above Unstaged, hide or reorder sidebar sections, and pick the default diff view (Diff, Split or Full file); ignore whitespace is also a setting.
- Text size (Settings › Appearance): Small, Regular or Large for the commit graph, the sidebar and the file lists, separate from row height.
- Code font size (Settings › Appearance › Diff): 11 to 16 pt for the diff, Blame, the conflict editor and the pull request diff; wrap long lines is also a setting.
- Optimize Repository, from the toolbar's repository menu or the command palette: writes a commit-graph so history and the graph load faster in big repositories.
- Show Reflog: where HEAD has been, with Checkout, Create Branch Here and Copy SHA on each entry, and the commit's details even when it is no longer in the graph.
- Ignore an untracked file, all files with its extension or its folder from the WIP file and folder menus, in `.gitignore` or, with Exclude Locally, in `.git/info/exclude` (this clone only).
- AI commit messages follow the branch name and the style of up to 5 recent commit subjects.
- AI requests keep only the header of lock and generated files (lockfiles, minified files, source maps, generated code).
- A `.aiignore` file at the repository root (gitignore-style patterns: `#` comments, `*`, `?`, `**`, `[...]`, `\` escapes, a leading or trailing `/`; case-insensitive; no `!` lines) keeps matching files out of every AI request.
- Generate Message works with Amend on: it covers the whole amended commit and improves the current message.
- Settings › AI › Explanations and Conflict resolution: Custom instructions, as for commit messages, and Reset to Default in each instructions box to clear it.
- Settings › AI › Show AI features: off hides every AI button.
- Regenerate in the AI card asks the provider again for a new answer.
- Conflict editor: Suggest Resolution sends the intent of the change (the message of the commit being replayed or cherry-picked, or the names of the branches being merged) and shows a short reason above the suggestion.
- Conflict editor: Suggest All suggests every unresolved conflict of a file, one request per conflict, each kept or skipped with its Use switch before Apply.
- Conflict editor: Undo AI puts the conflict editor back as it was before Apply from Suggest Resolution or Suggest All, in one step.
- Suggest Resolution and Suggest All are unavailable, with the reason, for a file matched by `.aiignore` or when `.aiignore` can't be read.
- Interactive rebase: Improve next to a reworded commit's message asks AI for a better message from the commit's diff and its current message; Apply puts it in the row.
- Create Pull Request: Generate next to Description writes the title and description with AI from the branch's commit messages, its diff against the base and the repository's pull request template; Apply fills the form.
- Settings › AI › Pull requests: Custom instructions, as for commit messages, with Reset to Default.
- Write a reply and Resolve or Unresolve conversation under each review thread of a pull request; threads collapse and expand with their chevron, and resolved ones start collapsed.
- Resolve with AI and Resolve manually in the merge box of a pull request with conflicts: Histq checks out its branch, merges the base branch into it and opens the conflict editor (Resolve with AI also starts Suggest All); commit and push to update the pull request.
