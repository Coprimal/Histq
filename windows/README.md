# Histq for Windows

The native Windows port of Histq: C# on .NET 10 with WinUI 3 (Windows App SDK), for Windows 11 on x64 and ARM64, with the same features as the macOS app. The macOS app lives in [`../App`](../App) and [`../Packages/HistqCore`](../Packages/HistqCore); the Swift sources are ported from commit `888c259` (v0.8.2), with the Swift tests translated as the behaviour spec.

Histq drives the user's installed Git for Windows (no bundled git).

## Status

- M0 (foundation and spike), M1 (window shell, tabs, sessions, workspaces) and M2 (commit graph, sidebar, search) are done.
- M3 (diff and staging, port baseline `fa39b0c`): the commit detail panel and file list, compare and multiple selection, the diff view on a Win2D table with find in file, image diffs and notices, the write path (stage, unstage, discard, ignore, commit, amend), hunk and line actions (stage, unstage, discard, revert into the working tree) and editing HEAD's message in place are in. Its exit run in the VM: one line staged on an LF file and on a CRLF file (`-HistqStageLineProbe` plus a real click on fx-wip), HEAD's subject edited with the body kept byte for byte, the image diffs and the binary notice, and the 5k-line diff scroll (`-HistqDiffScrollProbe` on fx-diff).

## Layout

| Path | What |
|---|---|
| `Histq.slnx` | The solution. |
| `global.json` | Pins the .NET 10 SDK (`10.0.100`, `latestFeature`). |
| `Directory.Build.props` | Shared settings: nullable on, warnings are errors, ordinal string comparison (CA1307/CA1309/CA1310) enforced. |
| `Directory.Packages.props` | Central package versions. |
| `src/Histq.Core` | `net10.0`, no Windows APIs: state paths, the git executable lookup and the git runner (more of HistqCore follows). Builds and tests on macOS. |
| `src/Histq.AskPass` | `histq-askpass.exe`, the `GIT_ASKPASS`/`SSH_ASKPASS` for network runs: prints nothing and exits 1 (the Mac's `/usr/bin/false`). Published into the App's folder by CI; the App does not reference it. |
| `tests/Histq.Core.Tests` | xUnit v3 tests for Core. The fixture repos are built by `../scripts/make-fixtures.sh` (`/bin/bash` on the Mac, Git Bash's `bin\bash.exe` on Windows). |
| `tools/FixtureBridge` | A SwiftPM tool (macOS 15) on `../Packages/HistqCore` that writes and reads the state formats for the cross-platform fixtures. Mac only. |

Later phases add `src/Histq.Platform` (Win32/WinRT) and `src/Histq.App` (the WinUI 3 app, unpackaged and self-contained).

## Local checks (macOS)

With the .NET 10 SDK installed in `~/.dotnet`, from the repo root:

```sh
~/.dotnet/dotnet test windows/tests/Histq.Core.Tests/Histq.Core.Tests.csproj
```

The Windows-only tests (Git for Windows lookup, `.exe` rules) skip on the Mac.

## Cross-platform fixtures

`tests/Histq.Core.Tests/Fixtures/` holds one file from each side with the four shared state formats (`{workspace, session, profiles, repoView}`: a `.histqws`, `session.json`, the profiles and a repo view); each side reads the other side's file:

- `macos-fixtures.json`: written by HistqCore through `fixture-bridge export` (`tools/FixtureBridge`, the Mac app's own encoder settings), read by `CrossPlatformFixtureTests`, which decodes every part with the C# types and requires the same JSON back.
- `windows-fixtures.json`: written by `CrossPlatformFixtureTests` (Windows-made relative `path`s and `~` homes, built with `PathFlavor.Windows` so the Mac writes the same file), read by `fixture-bridge check`, which decodes it with HistqCore and requires the same JSON back.

Every id is fixed, so both files are the same on every run. The C# writer runs only with `HISTQ_WRITE_FIXTURES=1`; without it the test fails when the committed file no longer matches the writer. Regenerate both from the repo root after changing a format, then check both without the variable:

```sh
swift run --package-path windows/tools/FixtureBridge fixture-bridge export windows/tests/Histq.Core.Tests/Fixtures/macos-fixtures.json
HISTQ_WRITE_FIXTURES=1 ~/.dotnet/dotnet test windows/tests/Histq.Core.Tests/Histq.Core.Tests.csproj
swift run --package-path windows/tools/FixtureBridge fixture-bridge check windows/tests/Histq.Core.Tests/Fixtures/windows-fixtures.json
~/.dotnet/dotnet test windows/tests/Histq.Core.Tests/Histq.Core.Tests.csproj
```

Regenerate on macOS, not Windows, so the files keep LF line endings. FixtureBridge only reads `Packages/HistqCore`; its build output goes to `tools/FixtureBridge/.build` (gitignored).

`qa-session-tab-states.json` is the VM's tab QA state, a `session.json` copied to `C:\HistqQA\state\tabs` (one window, tab paths `C:/HistqQA/fx/tabs/<name>`: pinned tabs and a pinned worktree pair, the groups Scratch, an unnamed collapsed one and Docs, a worktree pair, plain tabs, the archived `web` popped out, the closed group Old). `SessionStoreTests` writes it with the session store's own writer under `HISTQ_WRITE_FIXTURES=1` and always reads it back through the store and the window model; regenerate it on macOS with the same command as `windows-fixtures.json`:

```sh
HISTQ_WRITE_FIXTURES=1 ~/.dotnet/dotnet test windows/tests/Histq.Core.Tests/Histq.Core.Tests.csproj --filter "FullyQualifiedName~SessionStoreTests"
```

For the VM's tab QA, `fixture-bridge export-workspace <out>` writes a `.histqws` with HistqCore's own writer as if it were `C:\HistqQA\data\qa-tabs.histqws` (POSIX stand-in `/HistqQA/data/qa-tabs.histqws`): tabs docs (pinned), api and api-w2 in the group Docs, t1 and t2, each stored as `../fx/tabs/<name>`. `fixture-bridge check-workspace <file> <expected>` compares each tab's stored `path`, group and pin in a workspace the Windows app saved with the expected file.

## CI

`.github/workflows/windows.yml` runs on pushes to `main` and on pull requests that touch `windows/`, `scripts/make-fixtures.sh` or the workflow, and by hand (`workflow_dispatch`):

- `test` (windows-latest, x64) and `test-arm64` (windows-11-arm): `dotnet test` of `tests/Histq.Core.Tests`, with the runner's Git for Windows. Each job sets `core.autocrlf false` before checkout, so the scripts keep LF line endings under Git Bash.

The App builds only on CI (the WinUI XAML compiler does not run on macOS); the package job arrives with the App in phase 2.

## QA

The QA flags exist only in QA builds (`HISTQ_QA`: Debug, or `-p:HistqQa=true`); a Release build ignores them. Their full syntax is in `src/Histq.App/Debug/QaFlags.cs` and `Debug/SpikeHarness.cs`. Every flag takes a value (launch flags are `-Name value` pairs). Probes write `<stateDir>\Probes\<name>.json`, then quit as File › Exit does and exit 0 (ok), 1 (failed) or 3 (watchdog).

| Flag | What |
|---|---|
| `-HistqStateDir <dir>` | The state folder (session, preferences, `repo-view`, `Probes`, `Logs\crash.log`). Give each check its own emptied one. |
| `-HistqOpen <dir>` | Opens the folder in a tab of the front window. |
| `-HistqOpenWorkspace <file>`, `-HistqSaveWorkspace <file>` | Opens a workspace; saves one and exits (`workspace.json`). |
| `-HistqTabPosition left\|top`, `-HistqMoveTab`, `-HistqSelect`, `-HistqTabWalk`, `-HistqTabClickProbe` | Tab position and the tab probes. |
| `-HistqRowClickProbe auto\|<rows>\|sidebar\|sidebar:<refs>\|files` | Graph or sidebar row clicks, frames to highlight; `files`: the selected commit's file clicks, to the diff shown (`rowclick.json`). |
| `-HistqFind "<query>[;next\|prev…]"` | Opens the graph search with the query once the log is complete; with `-HistqOpenFile`, the open file's find in file. |
| `-HistqShowHidden YES` | The Local, Remote and Tags cards list their hidden rows. |
| `-HistqLoadProbe YES` | Launch to first rows and to the complete log drawn, in ms (`load.json`). |
| `-HistqRowsProbe <n>\|auto` | The first n (50) commits: hash, parents, full ref names (`rows.json`). |
| `-HistqScrollProbe <seconds>` | On a repo tab: the spike's scroll probe on its graph (`scroll.json`); with `-HistqSpikeLog <dump>`: the phase 5 spike (`spike.json`). |
| `-HistqWatchProbe YES` | The app makes an empty commit in the repo; ms until its row is drawn (`watch.json`). |
| `-HistqOpenFile <rev>:<path>` | Selects the commit (`HEAD`, a branch, a tag, a hash prefix) and opens the file's diff, as clicks do. Alone, the app stays up. |
| `-HistqDiffScrollProbe <seconds>` | With `-HistqOpenFile`: the scroll probe on the open file's lines (`diffscroll.json`). |
| `-HistqStageFileProbe <path>` | A write: stages the WIP file through its Stage File button; frames until the row moved, ms to the write's end and to the refreshed status (`stagefile.json`). |
| `-HistqStageLineProbe <path>:<line>` | A write: opens the WIP file's unstaged diff, selects the added line with that new-file number and presses its hunk's Stage button; ms to the write's end and to the diff read again, and what `git diff --cached` holds (`stageline.json`). |
| `-HistqAuthorFilter <email>` | Filters the graph by that author as Filter by This Author does: redraw ms, branch claims, rows dimmed and faded (`author-filter.json`). Alone, the app stays up. |
| `-HistqFocusLine <hash>` | Focuses the branch line through that commit (or a rev as `-HistqOpenFile` takes it) as a click on the line does: line commits, redraw ms, rows dimmed and faded (`focus-line.json`). Alone, the app stays up. |
| `-HistqToolWalk <tool>[,<runs>]` | Opens and closes `history:<path>`, `history-follow:<path>`, `blame:<path>` or `reflog` as its menu item and close button do (3 runs by default): ms to the first rows and to the end per run, and the median first rows (`tool-walk.json`). |
| `-HistqEditorRun "<path>:<step>[;<step>…]"` | Opens the working tree file in the editor as Edit File does, then runs the steps `insert@<line>:<text>`, `delete@<line>`, `undo`, `state`, `colours`, `save`, `keepmine`, `reload`, `diskchange`, `wait-file <ms>`, `wait-refresh <ms>`, `sleep <ms>`, `answer:<save\|dontsave\|cancel>` and `leave:<file:<path>\|tool:history\|esc>`: open to text, key to paint and key to colours in ms, undo depth, the text's bytes (length, sha256, equal to disk), save and leave results; a refused file writes its notice (`editor-run.json`). |
| `-HistqOpRun "<step>[;<step>…]"` | A write: runs the steps through the session's own calls, as the buttons and menus do: `commit`, `amend`, `edit-message`, `stage <path>`, `unstage <path>`, `discard <path>`, `stash-save`, `stash-apply`, `stash-pop`, `stash-drop`, `checkout <ref> [as <local>] [stash\|carry]`, `branch-create <name> [<from>] [checkout]`, `branch-rename <old> <new>`, `branch-delete <name> [force]`, `tag-create <name> [<at> [message…]]`, `tag-delete <name>`, `reset <soft\|mixed\|hard> <rev>`, `merge <rev> [ff\|ff-only\|no-ff]`, `ff <branch> <source>`, `rebase <upstream> [stash]`, `pick <rev> [<mainline>]`, `revert <rev> [<mainline>]`, `continue`, `abort`, `skip`, `resolve <path> <ours\|theirs>`, `undo`, `redo` and `state` (HEAD, the index tree, the worktree's raw hashes, refs with upstreams, stashes, the operation in progress and conflicted paths) (`op-run.json`). |

`scripts/qa-data.sh` (on the Mac): `fixtures [out]` zips the graph and 200k-commit fixtures (`fx-graph.zip`, `fx-big-200k.zip`), the 5k-line diff (`fx-diff.zip`), the image diffs (`fx-images.zip`) and the write checks' repo (`fx-wip.zip`: core.autocrlf=true and an identity in its own config, HEAD with a multi-line body holding U+202E, an LF and a CRLF file with two unstaged changed lines each, staged and untracked files), all to unzip into `C:\HistqQA\fx`; run write checks only in a fresh copy. `check-rows <fixture> <rows.json>` compares `rows.json` with `git log` of the same fixture; `check-scroll <scroll.json|diffscroll.json>` checks the frame-time thresholds (median 17.5, p95 33.4, max 100 ms); `dump` and `check` are the phase 5 spike's.

M4 adds (see the script's header for each): the fixtures `limits`, `endings`, `stash` and `ops` (`fixtures [out] <name…>` builds only the named ones) and `perf-fixtures [out]` (`fx-big-1m.zip` with a commit-graph, `fx-deep-file.zip`, `fx-big-file.zip`). `check-tool <tool-walk.json> <limitMs>` checks a tool walk's median first rows (160 ms for the file history gate on big-1m, 100 for the blame gate on deep-file); `check-oprun <op-run.json>` checks each op's undo and redo (the state after the undo equals the state before the op, the state after the redo the state after it; stops, aborts and refusals too). `exit-m4-plan [results-dir]` prints the M4 exit run: each probe run's fixture, its PowerShell launch with its flags, the probe file to copy back as `<results-dir>/<name>.json`, its crash.log check, and which run covers each undo journal kind; `exit-m4 <results-dir>` checks those files (the three perf gates, the 350 ms editor recolour median, the byte-exact save of `crlf-bom.txt`, the author filter, line focus and reflog probes, and `check-oprun` on every op run), prints PASS or FAIL per run and a summary, and exits 1 on any FAIL or missing file.

M5 adds the QA flags `-HistqSshProbe <name>` (Windows' own OpenSSH tools, a `histq-qa-<name>` key generated owner-only, `localhost` scanned and trusted into the state folder's own known_hosts, a changed key refused: `ssh.json`) and `-HistqSshProbeConnect <name>` (ssh to that host with the key, on the same state folder: `ssh-connect.json`; `-HistqSshHost <host>` replaces `localhost`), `-HistqNetEnvProbe <name>` (histq-askpass.exe next to Histq.exe, the token helper answering only its host, a background `ls-remote` failing as HostKey on the untrusted sshd and as Auth on a 401 responder: `netenv.json`), `-HistqCredentialProbe <name>` (Credential Manager write, read, list, overwrite, delete and an oversized secret refused, lengths only: `credential.json`), `-HistqTrustHost <host>` (the Trust Host dialog's scan and trust without clicks, into the real known_hosts: `trust-host.json`), `-HistqAutoFetchSeconds <n>` (the auto-fetch timer every n seconds while an offered interval is set, its events in `autofetch.json`), `-HistqOpenSettings general|profiles|ssh` (opens Settings at that pane) and `-HistqSshKey <path>` (the key of `-HistqOpRun`'s fetch steps `fetch-all [prune]`, `fetch <remote> [prune]`, `fetch-tag <remote> <tag>`, `remote-tags <remote>` and `bg-fetch [prune]`, which record the refs before and after, the remote's tags, typed errors and the failure toast's hint and Trust Host offer). `qa-data.sh` grades them: `check-ssh <ssh.json> [<ssh-connect.json>]`, `check-fetch`, `check-autofetch`, `check-hints` and `check-trust` (see the script's header; `remote-ssh` prints the sshd remote's steps). `exit-m5-plan [results-dir]` prints the M5 exit run (the sshd setup, each probe run in the order its VM state needs, with its PowerShell launch, seeds, probe file and crash.log check, then the cleanup and the manual items, including the exit-m4 perf gates again with auto-fetch off and with `-HistqAutoFetchSeconds 20`); `exit-m5 <results-dir>` checks those files, refuses a folder holding any file not on its list (a stale file is never graded), prints PASS or FAIL per run and a summary, and exits 1 on any FAIL or missing file.

M6 adds the QA flags `-HistqPushProbe <name> -HistqPushRepo <folder> -HistqPushUrl <ssh url>` (the push gate G1 with the installed app: a canary credential seeded as `Histq/qa.<profile id>.localhost`, the gate's decision withheld for the ssh push while the same credential attaches for `https://localhost`, a new commit pushed through a pre-push hook that dumps its env, then a stale lease refused as NonFastForward; the credential deleted after: `push.json`), `-HistqCloneProbe <name> -HistqCloneUrl <url> -HistqCloneDest <dest>` (a clone as the Clone dialog runs it, with `-HistqSshKey <path>` for an ssh URL: cloned, HEAD equal to `ls-remote HEAD`, progress lines: `clone.json`), `-HistqToastProbe <name>` (the footer's running status in the click's frame, toast kinds, titles and durations for Notifications All and Errors only, the Copy text redacted, a closed tab's cards gone: `toasts.json`), `-HistqSyncProbe <name>` (the Sync capsule on a local bare origin one commit ahead: pull fast-forward only, push, a rejected push with its hint and no prompt, fetch, the force-with-lease offer, a new branch's first push with its upstream: `sync.json`), `-HistqWorktreeProbe <name>` (add a worktree in `<stateDir>\wt <name>`, open it in a tab, merge into it and undo there, remove it, Checkout File from This Commit: `worktree.json`), `-HistqSubmoduleProbe <name>` (on a repo with a checked-out submodule: the submodule follows a checkout with auto-update on and stays with it off: `submodules.json`), `-HistqCloneDialogProbe <name> -HistqCloneUrl <url> -HistqCloneDest <dest>` (with `-HistqSshKey <path>` for an ssh URL; Repository › Clone… with Clone submodules on into a new tab, a failing `https://qa:<random>@…` clone showing no userinfo anywhere, Cancel removing the unfinished folder: `clonedialog.json`) and `-HistqPatchProbe <name>` (Copy and Save 2 Commits as Patch, the Apply Patch read, Apply as Commits, Undo and Redo, a conflicting patch's am banner, Abort: `patch.json`). The probes that change preferences need `-HistqStateDir` and put the old value back; each step lists `failed`, the checks it missed, and records lengths, booleans and shas, never a secret. `-HistqOpRun` gains the steps `pull <fastForward|fastForwardOnly|rebase> [autostash]`, `pull-branch <branch> <mode>`, `fetch-refspec <remote> <refspec>`, `prune-if-deleted <remote> <branch>`, `remote-add|remote-url <name> <url>`, `remote-rename <name> <new>`, `remote-remove <name>`, `set-upstream <branch> <upstream>`, `push-tag <remote> <tag>`, `delete-remote-tag <remote> <tag>`, `delete-remote-branch <remote> <branch>`, `delete-both <branch>`, `push-mirror <remote>`, `rename-remote-branch <remote> <name> <new>`, `worktree-add <branch|commit|new:<name>@<rev>> <path>`, `worktree-remove [force] <path>`, `worktree-prune`, `checkout-file <rev> <path>`, `apply-patch <file>`, `am <file>`, `submodule-list`, `submodule-update [init] [<path>]`, `submodule-sync [<path>]`, `submodule-add <path> <url>`, `submodule-remove [force] <path>`, `submodule-url <path> <url>` and `submodule-branch <path> <branch>` (refs, remotes, the remote's refs, worktrees, status, journal, submodules, `.gitmodules` and `submodule.*` config before and after, the outcome and typed errors). `qa-data.sh` grades `check-push <push.json>` and `check-toasts <toasts.json>`; `exit-m6-plan [results-dir]` prints the M6 exit run (the sshd setup with a `histq-qa-m6x` key made in the VM and the real known_hosts set aside, every probe run in its own root `C:\HistqQA\m6-exit\<name>` with its own bare remotes and seeded state folder, the op-runs, the exit-m4 perf gates again with `-HistqAutoFetchSeconds 20`, the real-click session, the cleanup and the manual items); `exit-m6 <results-dir>` checks those files with the probes' own field names, refuses a folder holding any file not on its list, prints PASS or FAIL per check and run and `exit-m6: PASS|FAIL, n of m passed`, and exits 1 on any FAIL or missing file.

VM sshd setup (Windows VM 2, done once in M5 phase 1): the `OpenSSH.Server` capability installed offline (`Add-WindowsCapability` through Windows' own servicing path; the VM has no internet), sshd on manual start (`Start-Service sshd` by an admin exec before an ssh check, `Stop-Service sshd` after), `ListenAddress 127.0.0.1` and `ListenAddress ::1` (loopback only; `ssh-keyscan localhost` tries ::1 first), `HKLM:\SOFTWARE\OpenSSH\DefaultShell` = `C:\Program Files\Git\bin\bash.exe` (so `git-upload-pack` is found). The QA user is an administrator, so sshd reads its keys from `C:\ProgramData\ssh\administrators_authorized_keys` (ACL: SYSTEM and Administrators full control only, inheritance off). Host name `localhost`; remote URL `ssh://<user>@localhost/C:/HistqQA/remote.git` (`<user>@localhost:C:/HistqQA/remote.git` works too), the bare remote cloned from the fx-ops fixture's `.git\origin.git`. After each check delete its `histq-qa-*` keys, their authorized_keys lines and any localhost line it added to the real known_hosts. Push over sshd (M6 phase 1, git 2.56.1 arm64): `git-receive-pack` is found under that DefaultShell too (`command -v git-receive-pack` gives `/clangarm64/bin/git-receive-pack`), so a clone, a push and a `--force-with-lease` push over `ssh://<user>@localhost/C:/HistqQA/remote.git` work with no `--receive-pack` or `remote.<name>.receivepack` fallback; a stale lease is rejected ("stale info") and the remote ref stays as it was.

Submodules in the VM come from an ssh URL, `ssh://<user>@localhost/C:/HistqQA/…/sub.git`: the check adds the submodule with raw git (`-c core.sshCommand=…` with its `histq-qa-*` key) and the app updates and clones it over ssh with the profile's key. Git refuses file-transport submodules by default, and the app never sets `protocol.file.allow` (`git grep -n "protocol.file.allow" windows/src` prints nothing); only the Core tests set `protocol.file.allow=always` (with `-c` or the `GIT_CONFIG_*` environment) for their own git calls.

The VM (Windows VM 2) runs only CI artifacts: `gh run download <run> -n Histq-win-arm64`, add `scripts/vm-install.ps1`, zip the folder, copy it into the VM's `Downloads` (`VMPalMachine --cli cp`), then `Expand-Archive` and `vm-install.ps1 -Folder <folder> -AppArgs '-HistqStateDir','C:\HistqQA\state\<check>',… -Wait` (`-Launch` alone starts it without arguments). Never build, clone or install toolchains in the VM. Keep fixtures and states in `C:\HistqQA`, unzip a fresh fixture before each check, and look for `<stateDir>\Logs\crash.log` after each run (a recovered or fatal exception is written there in every build).

## Build cache

.NET builds into each project's `bin/` and `obj/` (gitignored). NuGet packages are cached in `~/.nuget/packages` (on Windows CI `%USERPROFILE%\.nuget\packages`). There is no repo `nuget.config`; packages come from nuget.org.
