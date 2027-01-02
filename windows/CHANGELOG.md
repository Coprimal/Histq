# Changelog

All notable changes to Histq for Windows are listed here. Windows ships in the same version and the same GitHub release as macOS (see the root [CHANGELOG.md](../CHANGELOG.md) for the macOS notes). `scripts/publish-release.sh --windows` uses the `## [X.Y.Z]` section of the version being released as the Windows part of the GitHub Release notes.

## [Unreleased]

### Added
- Copy Worktree Name in a worktree's right-click menu.

### Fixed
- Checking out a branch, a commit or the files of one, creating a branch and checking it out, resetting, and taking back a Stash & Rebase that conflicts now work with git older than 2.44. Before, they failed with git's error. Removing a remote now also works with git older than 2.39.
- Undo of a discard no longer overwrites a file that changed since, such as one that was removed from the index and edited: it refuses, or leaves the file alone.
- Undo and redo of a discard also work when a file had become a folder, or a folder a file, and when a file was removed from the index but kept.
- Redo refuses when the branch it goes to has moved since, instead of going to another commit.
- An undo history file larger than 8 MB is read again instead of being lost.
- An undo history that Histq cannot read is kept as a copy beside the new one. Before, the next operation replaced it.
- Stash & Rebase and Stash & Checkout are refused while a merge, rebase, cherry-pick, revert or patch is stopped. Before, they could lose the state of a resolved merge or abort the stopped rebase.
- When a checkout with stashed changes stops halfway, for example because a large file cannot be downloaded, the changes stay in the stash, and the error names it. They were mixed into the half-done checkout.
- Staging or unstaging a very large number of files at once no longer fails because the list is too long.
- Commit messages and the author's name keep their letters when git's `i18n.commitEncoding` or `i18n.logOutputEncoding` is not UTF-8.
- When a stash ends a stopped merge whose pull had set your changes aside, Histq now names the stash that holds them.
- An interactive rebase is refused when the branch has changed since its list was read. Before, a new commit was dropped from the branch without a word.
- Interactive rebase: a commit without changes now takes its new message.
- Security: a repository from someone else could make Remove Worktree and Prune delete a worktree of another repository, or its records, through a link in its git folder. This is now refused.
- Removing a worktree is refused when another worktree, or the repository itself, is inside its folder. Before, git could delete that one with all its files.
- Ignoring a file no longer overwrites a change that another program makes to the ignore file at the same moment: it shows an error, and you can try again.
- Resolving a conflict or ignoring a file is refused on a network drive where Windows cannot tell where the file really is, as saving in the file editor already is.
- Saving the resolution of a conflict can no longer lose the file when Windows stops halfway while replacing it.
- Fetching or pulling a remote group that contains itself is refused, and the error names the group. Before, git started more and more processes and never ended.
- Security: strategy options in a repository's config could make a merge or a pull write files outside of the repository, through a link in it. A merge, a fast-forward and a pull are now refused while `branch.<name>.mergeOptions` names another strategy, a strategy option or an auto-stash, and a pull of more than one branch while `pull.octopus` names another strategy. Remove that setting, for example with `git config --unset-all branch.main.mergeOptions`, and try again. `--no-ff`, `--log` and `--signoff` still work.
- Security: with git's `rebase.backend` set to `apply`, a rebase or a pull with rebase could write outside of the repository through a linked folder in it. This is now refused.
- Pulling with rebase also works on a branch that has no commit yet.
- A clone that is already complete when you cancel it now opens instead of being deleted.
- A clone that fails or is cancelled removes only the folder that it made itself, never one that took its place meanwhile.
- The Files tab of an Azure DevOps pull request also shows the files when git cannot read the repository's `.gitmodules`.
- Updating a submodule whose folder was deleted checks it out again.
- Security: removing a submodule could delete the git data of another one, when a repository gives them names that lie inside each other or differ only in case. This is now refused.
- Removing a submodule keeps its git data when another folder still uses it, such as another submodule after a branch renamed them, a linked worktree, or the old folder of a submodule that moved. Before, commits that were only there could be lost.
- A submodule that moves to another folder on another branch can be updated after each switch.
- Security: a submodule folder whose `.git` leads to the repository around it is no longer updated or synced, and its URL is not changed. Before, that could change the repository around it.
- Adding, removing or changing a submodule is refused when `.gitmodules` is a link.
- Updating a submodule that is not checked out no longer writes over files that you put in its folder. It is refused until the folder is empty.
- Removing a submodule with its changes, while `.gitmodules` has changes that are not staged, no longer empties the submodule before git refuses.
- A discard is refused, and changes nothing, when it would delete more than it says: a file in the place of a submodule, a repository in the place of a file, a change that git was told to overlook (`git update-index --assume-unchanged`), or untracked files in the place of a tracked file that undo could not bring back.
- Undo of a discard also brings back untracked files that were in the place of a tracked file, and undo of a hard reset brings back the untracked and ignored files that the reset replaced.
- A discard that fails halfway can be undone.
- Discarding all changes with the untracked files keeps files that only your changed `.gitignore` ignores. Before, they were deleted, and undo did not bring them back.
- Security: deleting untracked files no longer deletes files outside of the repository through a junction that took the place of a tracked folder. This is now refused.
- Security: an error of a sign-in on GitHub, GitLab, Bitbucket or Azure DevOps now also masks a token that stands right behind a letter of another script, and the code of a sign-in in the browser.
- A sign-in on GitHub, GitLab, Bitbucket or Azure DevOps also works when the server writes a number of seconds like `900.0`. Before, it failed.
- Comments and descriptions on GitLab, Bitbucket and Azure DevOps show tables as these sites do: `|` splits a cell also inside code, `\|` shows as `|`, and lines are a table only when the row of dashes has as many columns as the header. A line of text right after a table no longer undoes the table.
- In the same texts `~~~a~~~` and `~~a~` are no longer struck through, a blank line in a code block or suggested change of a list item keeps its extra spaces, and a numbered item that is indented by four spaces, but too little for a list of its own, continues the text above it. Other rare cases now follow GitHub Flavored Markdown too.

## [0.9.1] - 2026-12-29

### Changed
- The commit card gives a long message more room, and Show More grows the card over the file list to read more of it.
- The graph, commit search, diffs, patches and conflicts now come from one core that both apps share.
- A repository that names a network path (`\\server\share`) in its own files is not opened, or its changes are not read, and Histq says so. Fetching from and pushing to such a path works as before when it is your own remote.

### Fixed
- Security: opening a file, a conflict or a pull request template could run a program that a downloaded repository names. The same went for the preview of a patch, and for comparing a commit with the working tree when the repository has submodules.
- Security: updating a submodule whose repository is damaged could change the repository around it.
- Security: the preview or the apply of a patch file could contact a server that the patch names.
- Security: the file editor checks that the file it opened is really the one inside the repository before it reads it.
- When Windows fails halfway through a save in the file editor, the new content is no longer deleted with the old file.
- The graph says when a commit search failed, and tries it again.

## [0.9.0] - 2026-12-21

### Added
- The first Windows release: a native WinUI 3 git client for Windows 11 (x64 and ARM64) that drives the Git for Windows you already have, with the same features as the macOS app.
- A per-user installer for each architecture (`Histq-win-arm64-Setup.exe`, `Histq-win-x64-Setup.exe`, built with Velopack), and a portable zip per architecture.
- Updates inside the app: it checks 10 seconds after launch and then once a day, downloads a newer version in the background, and installs it when you quit or from the Update button in the toolbar. Help › Check for Updates checks on demand, and Help › About shows the update status.
- `.histqws` workspace files open in Histq when you double-click them; a second launch with a workspace file or a folder opens it in the running window.
- The Trust Host dialog names the remote it scans (for example "Remote origin") and reads a remote with a port (`ssh://git@host:2222/repo`) as that host and port; with several ssh remotes and no host from ssh it lists them and guesses none.
- The terminal drawer shows "Shell is not reading: input dropped" for a few seconds when the shell does not read its input and the input is refused.
- Secrets in the commit text that Catch Up sends to an AI provider are redacted.
- One streamed AI answer ends after 10 minutes with the usual "timed out" message, keeping the text received so far.
