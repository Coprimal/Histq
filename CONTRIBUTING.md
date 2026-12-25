# Contributing to Histq

## Setup

You need Xcode 27 (the version `project.yml` names; the app compiles macOS 26 APIs behind availability checks), git
2.36 or later, and XcodeGen. `project.yml` is the source of truth: `Histq.xcodeproj` is generated from it and
git-ignored. Run `xcodegen generate` again after you change `project.yml` or add, move or delete a source file.

The app links the Rust core (`core/`), whose built library is not in git. Build it once after a clone and in every new
worktree, before `swift test`, `xcodegen`, `xcodebuild` or opening the project. It needs
[rustup](https://rustup.rs) and the config of [Cargo build cache](#cargo-build-cache). `--all` also builds the Windows
libraries, with `cargo-xwin` and Homebrew's `llvm`; for the Mac app alone, `--apple` is enough and needs neither.

```sh
brew install xcodegen llvm && cargo install cargo-xwin --version 0.24.2 --locked
scripts/build-core.sh --all   # after creating .cargo/config.toml, see "Cargo build cache"
xcodegen generate
open Histq.xcodeproj
```

## Build and test

From the repository root:

```sh
xcodegen generate && xcodebuild -project Histq.xcodeproj -scheme Histq -configuration Debug -skipPackagePluginValidation build
cd Packages/HistqCore && swift test   # core tests (Swift Testing)
```

Both need the Rust core's library (see [Setup](#setup)). Without it they stop with `local binary target 'HistqCoreFFI'
at '…' does not contain a binary artifact`: run `scripts/build-core.sh --all`. From then on `xcodebuild` and Xcode
rebuild the library by themselves when the Rust source changes. `swift test` alone does not: after such a change, run
`scripts/build-core.sh --apple` first.

The C# build and tests (`dotnet`, [windows/README.md](windows/README.md#local-checks-macos)) need the core as well. On
the Mac that is `scripts/build-core.sh --host`, which `--all` includes; `dotnet` never rebuilds it, so run it again
after a change to the Rust source.

`-skipPackagePluginValidation` is needed because the terminal uses SwiftTerm, whose package has a build-tool plugin.
Xcode asks you once to trust a package plugin; `xcodebuild` cannot ask, so without the flag the build fails on plugin
validation. Pass it to every `xcodebuild` call on this project, including `-showBuildSettings`.

Never pass `-derivedDataPath` to a local `xcodebuild`: the default DerivedData folder is the one Xcode uses, so a
command-line build and Cmd-R in Xcode share one cache instead of building twice.

## Cargo build cache

The Rust core (`core/`) builds on an external SSD, never into a `target/` in the checkout. A repo-root
`.cargo/config.toml` (gitignored, one per machine and per worktree) sets the folder for every build: `cargo test`,
`cargo clippy`, rust-analyzer and the build scripts. Create it before the first cargo command:

```sh
cp .cargo/config.toml.example .cargo/config.toml   # set the volume path if it differs
mkdir -p /Volumes/Thi2TB/cargo-target/Histq
cargo metadata --no-deps --format-version 1 | jq -r .target_directory   # prints that folder
```

All worktrees share this folder, so build in one of them at a time. An environment `CARGO_TARGET_DIR` overrides the
file: leave it unset. `rust-toolchain.toml` pins the Rust version, and rustup installs it on first use. The dev profile
in the root `Cargo.toml` stays identical to the one in `~/.cargo/config.toml`; otherwise Cargo compiles each dependency
twice.

- **SSD unplugged:** builds fail, because `/Volumes` belongs to root and Cargo cannot create the folder. Nothing falls
  back to the internal disk. Plug it in and run again; the cache stays valid.
- **The SSD mounts as `Thi2TB 1`:** another volume has the same name. Eject that one, then mount the SSD again.
- **Free space:** run `cargo sweep` in the repository root; it follows the same config.

## Signing

Debug is signed with Developer ID like Release (team in `project.yml`), so Keychain items (the GitHub token, AI keys)
and macOS grants survive rebuilds. Without that certificate, add these overrides to every `xcodebuild` build; macOS
then asks again for Keychain access and grants after each rebuild:

```sh
CODE_SIGN_IDENTITY=- CODE_SIGN_STYLE=Automatic DEVELOPMENT_TEAM=
```

## OAuth apps

"Sign in with GitHub" and "Sign in with GitLab" use the OAuth device flow with Histq's own registered apps; "Sign in
with Bitbucket" and "Sign in with Microsoft" (Azure DevOps) use the authorization code flow in the browser, back to
Histq at `http://127.0.0.1:47823/callback` (Bitbucket) or `http://localhost:<random port>` (Microsoft, with PKCE).
Their IDs are public values, set as build settings in `project.yml` and read from Info.plist. With an empty GitHub ID,
Settings › Integrations shows how to set it; with an empty GitLab ID, gitlab.com has no sign-in. A personal access token
(an API token on Bitbucket) works either way.

| Provider | What to register | Build setting (Info.plist key) |
| -------- | ---------------- | ------------------------------ |
| GitHub | An OAuth App with "Enable Device Flow" checked. | `HISTQ_GITHUB_CLIENT_ID` (`HistqGitHubClientID`) |
| GitLab (gitlab.com) | An application with Confidential off (a public client), scopes `api`, `read_user`, `read_repository` and `write_repository`, and the device authorization grant enabled. | `HISTQ_GITLAB_CLIENT_ID` (`HistqGitLabClientID`) |
| Bitbucket (bitbucket.org) | An OAuth client (Workspace settings › OAuth clients) with the grant types Authorization code and Refresh token, the callback URL `http://127.0.0.1:47823/callback`, and the scopes Account read, Workspace membership read, Repositories read and write, Pull requests read and write, Pipelines read. | `HISTQ_BITBUCKET_CLIENT_ID` (`HistqBitbucketClientID`), and the secret below |
| Azure DevOps (Microsoft Entra) | An app registration (Entra admin center › App registrations) with supported account types "Multiple Entra ID tenants", the platform Mobile and desktop applications with the redirect URI `http://localhost`, Authentication › Allow public client flows: Yes, no client secret, and the delegated API permission Azure DevOps › `user_impersonation` (users of another tenant need their admin's consent until the app is publisher verified). Personal Microsoft accounts can't sign in to Azure DevOps through Entra apps. | `HISTQ_AZURE_CLIENT_ID` (`HistqAzureClientID`) |

A GitLab Self-Managed account can use its own application (registered the same way on that instance): its Application
ID goes in the Add Account form and is kept with the account in the profile.

Only public client IDs are committed. Never commit a client secret.

Bitbucket requires its client secret for the token requests. It lives only in `Config/Secrets.xcconfig`, which is
gitignored and never committed (there is no placeholder in the repository either): create it yourself with one line,

```
HISTQ_BITBUCKET_CLIENT_SECRET = <the OAuth client's secret>
```

The tracked `Config/Base.xcconfig` (the app target's `configFiles`) includes it when it exists, and Info.plist gets it as
`HistqBitbucketClientSecret`. Without the file the value is empty and "Sign in with Bitbucket" is hidden; Bitbucket API
tokens still work. Do not paste the secret into chats, logs or issues, and check with `git status` that the file stays
untracked. `scripts/check-build-parity.sh` compares only whether the secret is set in both builds, never its value.
Once the file exists, `xcodebuild -showBuildSettings` (and Xcode's build log) prints the secret: pipe it through
`grep -v SECRET`, and never paste unfiltered build settings anywhere.

## Fixtures

`scripts/make-fixtures.sh build/qa/fx` builds deterministic git repositories for tests and QA, isolated from your git
config: `graph` (branches, merges, tags, stashes, a remote, a worktree, uncommitted changes), `graph-origin.git`,
`graph-wt`, `conflict` (a merge stopped on 3 conflicted files), `conflict-rebase`, `conflict-pr` (a clean `main` with
no local `feature`; `origin/feature` conflicts with `main` in 3 files, the stub's pull request #1),
`conflict-pr-origin.git` (its bare remote: `main`, `feature` and `refs/pull/1/head` = `feature`) and `expected/`.
`--big N` adds `big` (N commits); `--perf-extra` adds the UX latency benchmark's large-content fixtures (see there);
`--portable` skips `graph-wt`, for git older than 2.48. The script refuses `/`, your
home folder and any non-empty folder it did not create. Everything under `build/` is git-ignored.

Submodule QA uses `build/qa/view/make-submodules.sh <root>`, a maintainer script kept outside git in `build/qa/view/`
(not in `scripts/`). It builds `<root>/subs` (`build/qa/view/fx/subs` with `<root>` = `build/qa/view/fx`): six
submodules, one in each state (clean with a nested submodule, moved, dirty, on a branch, not initialized, never cloned),
the branches `sub/bump`, `ff/behind` and `ff/diverged`, and their bare sources `<root>/subs-*.git`. Its own git calls
allow `file://` submodules; Histq does not, so Initialize on `vendor/never` shows git's refusal.

## Benchmark

The graph benchmark parses and lays out 50,000 commits and must finish in under 2 seconds. It runs only when
`HISTQ_BIG_FIXTURE` points at a big fixture (an absolute path):

```sh
scripts/make-fixtures.sh build/qa/fx --big 50000
export HISTQ_BIG_FIXTURE="$PWD/build/qa/fx/big"
cd Packages/HistqCore && swift test -c release --filter GraphLayoutTests
```

## Reload benchmark

`scripts/perf-reload.sh <Histq.app> <repo> <cycles> [extra app args...]` measures how long the app takes to show a
new commit. It launches the app in the background (`open -g`, `-HistqBackground YES`, state in `build/qa/perf/state`,
wiped first), waits for the first full load, then per cycle edits a tracked file and commits it, and prints one row
for the WIP reload (`<k>w`) and one for the commit reload (`<k>`): M1 (`graph-reload` minus the watcher's `refresh`,
in ms), the counts of `log-start`, `log-again`, `graph-reload`, `branch-map-start` and cancelled branch maps, the
`log-reload` steps and the last `mem` line. A summary follows (M1 median and max, cycle 5 / median, peak memory after
the first load and at the end). It quits only the instance it started.

Use the Debug app or a measurement build (Release with `HISTQ_PERF`, which honours the state dir and writes the
timing logs), never the plain Release build (it ignores `-HistqBackground` and would come to front). The repo is a
disposable APFS clone of a big fixture, with a commit-graph and git maintenance off. After the runs, build plain
Release again so DerivedData does not keep the perf build:

```sh
scripts/make-fixtures.sh build/qa/bigfx --big 1000000
mkdir -p build/qa/perf && cp -cR build/qa/bigfx/big build/qa/perf/big-cg
git -C build/qa/perf/big-cg -c maintenance.auto=false -c gc.auto=0 commit-graph write --reachable
xcodebuild -project Histq.xcodeproj -scheme Histq -configuration Release -skipPackagePluginValidation \
  SWIFT_ACTIVE_COMPILATION_CONDITIONS='$(inherited) HISTQ_PERF' build
# the app: <BUILT_PRODUCTS_DIR of -configuration Release -showBuildSettings>/Histq.app
scripts/perf-reload.sh <Histq.app> build/qa/perf/big-cg 5
xcodebuild -project Histq.xcodeproj -scheme Histq -configuration Release -skipPackagePluginValidation build
```

The script refuses a repo outside `build/qa/perf/` or with uncommitted changes, and resets it to its starting tip at
the end (`git reset --hard`), so its test commits are dropped. They are dated after the fixture's tip (its commits are
dated up to 2027), a minute apart, with `maintenance.auto` and `gc.auto` off.

## UX latency benchmark

`scripts/perf-ux.sh` times what a click does: how soon the app shows a reaction, when the content is in, and which git
processes each click or operation runs. It reads the timing lines a Debug build or the measurement build writes to
`timing.log` in its state folder (`select`, `placeholder`, `content`, `op-click` / `op-start` / `op-end` /
`op-settled`, `op-feedback`, one `git <verb> <ms> <repo>` line per git process, `tab-shown`, `focus`, `tab-frame`,
`walk …`, `ui-step`, `main-stall`). Everything
lives under `build/qa/perf/ux/`: the fixtures in `fx` and `base`, a fresh APFS copy per run in `run` (removed after
the run), the logs in `results/<label>/`, the measurement app and its stamp in `app-perf`.

Set up the fixtures once (they are only read; each run works on its own copy):

```sh
scripts/make-fixtures.sh build/qa/perf/ux/fx --big 50000 --perf-extra --many-refs
mkdir -p build/qa/perf/ux/base && cp -cR build/qa/perf/ux/fx/big build/qa/perf/ux/base/big-cg
git -C build/qa/perf/ux/base/big-cg -c maintenance.auto=false -c gc.auto=0 commit-graph write --reachable
git clone -q . build/qa/perf/ux/base/self && git -C build/qa/perf/ux/base/self checkout -q --detach 399b9ee
```

`--perf-extra` adds the large-content fixtures of the extra scenarios (below, about 30 s): `deep-file`
(`src/Engine.swift`, 20,000 lines changed by 5,000 commits, 20 scattered lines each, renamed from `src/OldEngine.swift`
1,000 commits before HEAD), `big-file` (`Sources/Big.swift`, exactly 2,000,000 bytes of Swift, under the 2 MiB
`RepoSession.fileSizeLimit`, one line changed in HEAD), `big-conflict` (a merge stopped on `Sources/Conflict.swift`,
1,847,600 bytes, both modified, 200 conflict regions), `long-line` (`data/long.json`, one line of JSON, 1,000,000 bytes
with its newline, one value changed in HEAD) and `many-files` (HEAD adds 50,000 small files under
`pkgNN/modNN/`). The graph and history scenarios also read the 1M-commit fixtures of the reload benchmark, copied per run
and never written: `build/qa/perf/big-cg` (with a commit-graph) and `build/qa/perf/big` (the same repo without one;
`cp -cR build/qa/bigfx/big build/qa/perf/big`; the harness refuses it once it has one).

`--many-refs` (needs `--big`) adds `many-refs` for the main-thread stall scenarios: an APFS clone of `big` with 500
local branches `feature/bNNNN` (200 with an upstream, written in bulk to `.git/config`), 5,000 `refs/remotes/origin/*`
and 2,000 tags (500 annotated), spread over the history and packed. Its `origin` URL (`../many-refs-origin.git`) is
deliberately missing, so no fetch can prune the remote branches. The script rebuilds every fixture of its output
folder (same bytes), so to add `many-refs` to an existing `fx`, build it in a scratch folder and move it:

```sh
scripts/make-fixtures.sh build/qa/perf/ux/fx-mr --big 50000 --many-refs && mv build/qa/perf/ux/fx-mr/many-refs \
  build/qa/perf/ux/fx/ && rm -rf build/qa/perf/ux/fx-mr
```

Measure on the measurement build: Release with the DEBUG launch seams on the app target only (`HISTQ_SEAMS`, which no
package target reads), copied to `app-perf` and stamped with the source state it was built from. Scenario mode refuses
an app under `app-perf` whose stamp no longer matches `App`, `Packages`, `project.yml` and the Rust core (`core`,
`Cargo.toml`, `Cargo.lock` and `rust-toolchain.toml`; `scripts/perf-ux.sh check-stamp` exits 1: build it again). After
measuring, always build plain Release again, so DerivedData never keeps the measurement build:

```sh
xcodebuild -project Histq.xcodeproj -scheme Histq -configuration Release -skipPackagePluginValidation \
  HISTQ_SEAMS='HISTQ_PERF DEBUG' build
# the app: <BUILT_PRODUCTS_DIR of -configuration Release -showBuildSettings>/Histq.app
ditto <that Histq.app> build/qa/perf/ux/app-perf/Histq.app && scripts/perf-ux.sh stamp
scripts/perf-ux.sh "$PWD/build/qa/perf/ux/app-perf/Histq.app" all 3 baseline   # or one scenario
xcodebuild -project Histq.xcodeproj -scheme Histq -configuration Release -skipPackagePluginValidation build
```

`scripts/perf-ux.sh <Histq.app> <scenario|all> [runs=3] [label] [-- <extra app args…>]` runs each scenario `runs`
times. A Debug app passed by path works too (smoke runs; not stamp-checked); never pass the plain Release build (it
ignores `-HistqBackground` and would come to front, so the script refuses a build without the launch seams). Each run
copies the fixture, sets the scenario's state with plain git, launches the app in the background (`open -g`,
`-HistqBackground YES`, its own state folder, `-HistqLayout classic`, `-NSAppSleepDisabled YES` so App Nap never
slows the background app), waits for the scenario's end line and then 2 s without a new line, 4 s for the stall
scenarios (`main-stall` and `ui-step` lines do not count, so a stall's own line never extends the wait; a stall writes
its line only when it ends, so the longer wait outlasts a 2.5-3 s stall instead of quitting the app inside it), quits
only that instance, and copies
`timing.log`, `refresh.log`, `operations.txt`, the load average (`uptime`), the shared QA preferences
(`com.math2it.histq.qa`; autoStash, pullMode and pruneOnFetch also go to the `.meta` file) and the front app check
to `results/<label>/<scenario>-<run>.*`; `results/<label>/HEAD` records the commit and source stamp of each
invocation. The script waits while any `xcodebuild` runs: no measurement during a
build. The machine is often busy: compare minimums over runs, taken at a 1-minute load average below 15.

Scenarios (27 in `all`, plus 2 checks):

- Reads: `sel-adjacent` (60 adjacent commits of `big-cg`, 300 ms apart, down and back), `sel-repeat` (120 at 30 ms,
  as a held arrow key), `sel-far` (40 commits 97 rows apart: cold), `sel-wip` (the WIP row between commits),
  `file-commit` (the 6 files of d8b266d in `self`, up to the 5520-line `RepoSession.swift`), `file-wip` (3 changed
  files; then the open file is changed from outside), `tabs` (tabs on `self`, `graph` and `big-cg`, 2 rounds; then
  `big-cg` is changed from outside while hidden, and tabs 1 and 2 are shown once more).
- Writes, on `graph` unless noted: `checkout-clean`, `checkout-dirty` (autostash), `checkout-big` (`big-cg`),
  `checkout-fail` (a change that conflicts with the target, autostash off: must fail), `commit` (through the WIP
  panel's commit box), `commit-fail` (a pre-commit hook that exits 1: must fail), `outside-edit` (`commit`, then a
  tracked file is changed from outside 1 s after the operation settled), `stash`, `stash-many` (300 changed files),
  `stash-pop`, `rebase`, `rebase-interactive`, `rebase-abort` (`conflict-rebase`), `fetch` (a new commit in the origin
  copy), `pull` (`feature`, behind 1), `push` (`develop`, ahead 1).
- Pull requests, on `conflict-pr` with the GitHub stub answering 300 ms late: `pr-open` (opens pull request #1
  twice), `pr-open-slow` (files 900 ms, checks 600 ms late), `pr-action` (merge), `pr-mergeable` (GitHub still
  computing mergeability: the first answer and 3 re-asks).
- Checks, not in `all` (name them): `tabs-ignored` and `tabs-tracked`, the `tabs` walk with `big-cg` on its WIP (one
  tracked file changed before launch). While it is hidden, a file that `info/exclude` ignores (`perf-ignored/out.txt`)
  or a tracked file is changed. The hidden tab asks `git check-ignore` about the changed files: an ignored file holds
  nothing and the tab comes back with its WIP as it was (no `placeholder` after its `select tab`); a tracked one holds
  the status, and the tab comes back on the WIP placeholder until the status is read. Their `proof` column fails by
  design (the WIP row was already there, so no graph line follows).

Extra scenarios, not in `all` (name them; each takes from 10 s to 2 min on a Debug build), with the seams and lines
below:

- Panel 2: `history-big` (`-HistqToolWalk history:src/f1.txt,3` on a copy of the 1M `big-cg`), `history-nocg` (the
  same on the 1M copy without a commit-graph), `history-follow` (`history-follow:src/f1.txt,3` on `big-cg`),
  `history-close` (`history:src/f1.txt,3,300` without a commit-graph: closed 300 ms after each open), `blame-deep`
  (`blame:src/Engine.swift,3` on `deep-file`), `files-50k` (the `many-files` commit, `-HistqFileWalk 5,500`).
- Graph, on the 1M `big-cg`: `menu-row` (`-HistqMenuWalk row,20,40000`), `menu-badge` (`badge,6,1`: its only badges
  are `main` on row 0 and `topic` a few rows down, so the walk goes from the top one row apart), `shift-click`
  (`-HistqShiftWalk 5,900000`), `hide-ref` (`topic` moved 50 commits past `main` in the copy, so hiding it removes
  the 50 rows above `main`; `-HistqSelect commit:<row 500,000>`, which centres that row, then `-HistqHideWalk topic,3`,
  so each reload restores an anchor off the top that moves by 50 rows), `find-open` (`-HistqFindWalk 5`),
  `scroll-big` (`-HistqScrollWalk 40`).
- Large files: `diff-2mb` and `diff-2mb-full` (the `big-file` commit's file in Diff and in Full file mode,
  `-HistqDiffMode diff|full`, `-HistqFileWalk 1,5000`), `editor-2mb` (`Sources/Big.swift` in the editor,
  `-HistqEditorRun`: 2.5 s, then 20 keys, 2.5 s apart, so the load's colouring and each key's recolour end before the
  next key: 7 near the start (`insert:1:/*`, then 5 letters before it at line 1 while the comment stays open below, then
  `insert:2:*/` closing it), 7 letters at the middle line (the copy's `wc -l` / 2) and 6 digits appended at the end;
  ends on `done` and the last key's `editor-colour key`), `conflict-big` (`-HistqSelect conflict:Sources/Conflict.swift -HistqResolve repeat=5`: 10
  ticks; ends on `resolve state:` in `operations.txt`), `long-line` (`-HistqSelect commitfile:` of the `long-line`
  commit's `data/long.json`; ends on `row-draw diff`) and `long-line-blame` (its blame through the palette's Blame… and
  `-HistqFileSearchPick`, which keeps it open: `-HistqToolWalk` closes a blame as soon as it is read, before it draws;
  ends on `row-draw blame`).
- Pull requests, on `conflict-pr`, the stub 300 ms late: `pr-open-pages` (`pr-open` with `-HistqGitHubStubPageSize 5
  -HistqPRStubComments 30 -HistqStubPageSeed YES -HistqGitHubStubFiles 300`, 10 s per walk step),
  `pr-open-pages-gitlab` (the same with `-HistqHostingStubKind gitlab`), `pr-open-gitlab`, `pr-open-bitbucket`,
  `pr-open-bbdc`, `pr-open-azure` (`pr-open` with that `-HistqHostingStubKind`; Azure diffs the pull request's files
  locally, so `-HistqGitHubStubFiles` changes nothing there), `pr-reply`, `pr-resolve`, `pr-react` (`-HistqSelect pr:1
  -HistqPRAction reply|resolve|react`; end on `content pr 1 action <kind> settled`, or 3 s after `… action <kind>
  ok|failed` when no re-fetch logs `settled`).

Main-thread stall scenarios, not in `all` either (name them; they read the watchdog's `main-stall` lines, below). Each
checks its fixtures first and names the command that makes a missing one:

- Many refs, on `many-refs` with auto-fetch off (`-autoFetchMinutes 0`, so neither the timer nor the remote tag
  listing on open runs against the missing origin): `sidebar-refs` (`-HistqSelect sidebar:branches -HistqUIWalk
  ref,30,300`), `sidebar-tags` (the same, starting on the Tags tab), `palette-refs` (`-HistqOpenPalette ""
  -HistqPaletteType main`: the palette opened, `main` typed key by key, closed and opened 3 more times; ends on
  `palette frame open 4`), `menu-badge-refs` (`-HistqMenuWalk badge,10,5000`), `refs-refresh` (nothing driven: once the app
  caught up after `content log-complete` (a non-`git`, non-`http` line stamped at least 1 s after it, a `main-stall`
  line included, so the moves never start inside a post-load stall; else 15 s after it was seen), `git branch -f
  feature/b0300` 3 times, 2 s apart, between `main~10` and `main~20`; each move is a `refs-edit <ms> …` line in the
  `.meta` file (`<ms>` = the last log line before it), then a `refs-refreshes <n>` line once it is done (`n` = the
  `refs` refresh lines in `refresh.log` by then); the run ends once `refresh.log` has more such lines than the last
  count, i.e. a refresh started after the last move, then the quiet wait, so the refresh's own stall is in the log;
  without one it times out and is NOT EXERCISED).
- Typing and views: `wip-type` (`graph` with stash-many's 300 changed files, staged, `-HistqSelect wip -HistqUIWalk
  type-commit,20,150`), `filter-50k` (the `many-files` commit's Files search, `type-filter,10,200,pkg07/mod3`),
  `file-search-50k` (the palette's Blame… file search ranking the 50,000 files, `-HistqFileSearch file19`, no pick;
  launched on `-HistqSelect commit:<HEAD~1>`, the 1-file README commit, so the launch overview never lists HEAD's
  50,000 files beside the search; ends on `content file search`), `diff-wrap` / `diff-resize` (the `big-file` commit's 2 MB diff in Diff mode, then
  `wrap,6,500` / `resize,10,200`; the diff must be in before the first step, and a `content file Sources/Big.swift
  failed` line makes the run NOT EXERCISED), `conflict-type` (`big-conflict`,
  `type-conflict,20,150`), `blame-click` (`deep-file`'s blame, opened as `long-line-blame` opens it, then
  `blame-gutter,20,150,0`).
- 1M commits (`big-cg`): `line-arm-1m` (`line-arm,5,500,900000`: the line focus armed through row 900,000, whose line
  runs up to row 0) and `idle` (60 s from `content log-complete`, nothing driven: the noise floor; a run without that
  line times out and is NOT EXERCISED, so a slow load never gives a short or empty noise floor).

The seams (DEBUG launch arguments; each `*Walk` logs `walk start …` and `walk done`):

| Argument | What it does |
| --- | --- |
| `-HistqToolWalk <history\|history-follow\|blame\|reflog>[:<path>],<n>[,<close-ms>]` | Once the log is laid out, opens panel 2's tool on `path` (root-relative; `history-follow` with Follow on) as its menu item does, waits for its read to end (`tool-load`; a history's stream, not only its first page) or only `close-ms`, closes it (the close cancels a read still running; the walk awaits that read's end), n times 300 ms apart. |
| `-HistqMenuWalk <row\|badge>,<n>,<stride>` | Builds (does not show) the context menu of n graph rows `stride` apart from the top, or of the first badge at or after each, 50 ms apart (`menu-built`). |
| `-HistqShiftWalk <n>,<row>` | Proposes the Shift-click range from the selected row to `row` n times, 100 ms apart, without selecting it (`shift-range`). |
| `-HistqHideWalk <ref>,<n>` | Hides and shows `ref` n times as its Hide item does, each waited for until the log is read again (`restore-scroll` per graph reload). |
| `-HistqFindWalk <n>` | Opens the find bar as ⌘F does, waits for its index, closes it, n times (`find-index`). |
| `-HistqScrollWalk <pages>` | Scrolls the graph down one visible height at a time, drawing each step (`scroll-page`). |
| `-HistqResolve repeat=<n>` | Ticks then unticks side A of conflict 1 n times, each waited for until Output shows it (2n `conflict-tick`); then `resolve state: …` in `operations.txt`, no `walk done`. |
| `-HistqGitHubStubPageSize <n>` | With `-HistqGitHubStub YES`: every GitHub stub list answers n items a page with a `Link` header (`next`, `last`); GitLab's REST lists send `X-Next-Page` / `X-Total-Pages`. |
| `-HistqGitHubStubFiles <n>` | With `-HistqGitHubStub YES`: the stub's pull request #1 changes n files, for every stub kind except Azure (which diffs the files locally). |
| `-HistqUIWalk <step>,<n>[,<ms>[,<arg>]]` | Once the refs, the whole log and the worktrees are read and the step's view can act (up to 2 min), logs `walk start ui <step> <n> every <ms> ms`, then n times `ui-step <step> <i>` and the step, `ms` apart (default 300), then `walk done`. Steps: `ref` (selects a ref as a sidebar row's tap, round-robin over local branches, remote branches and tags, each spread over its list; switches the sidebar tab), `wrap` (flips Wrap Long Lines, put back before `walk done`), `resize` (the window 200 pt wider on odd steps, back on even ones), `type-commit` (one key into the WIP commit summary, shown only with a staged file), `type-filter` (one key into the commit detail's Files search), `type-conflict` (one key at the end of the conflict Output), `blame-gutter` (a click on the blame gutter at row `<arg>` + i − 1, `<arg>` 0 by default), `line-arm` (arms the graph's line focus through table row `<arg>`, as the hover's dwell does; needs `<arg>`). The `type-*` steps type `<arg>`'s characters in turn, else `e`; `wrap` and `resize` wait for the open file's diff. The view steps (`type-*`, `blame-gutter`, `line-arm`) write `ui-did <step> <i> <outcome>` to `operations.txt`; `no-focus` means nothing was typed (the field never took the focus within 200 ms). A run is NOT EXERCISED unless every `ui-step` is in and, for a view step, n `ui-did` lines other than `no-focus`. |
| `-HistqStallProbe <ms>` | Blocks the main thread once for `ms`, about 2 s after launch: the watchdog's self-test (one `main-stall` of about `ms`). |

The lines they read (`timing.log`, ms):

- `tool-load <history|blame|reflog> first=<ms> done=<ms> n=<entries>`: a panel 2 tool's read, from its open (a file
  history and a blame stream: `first` is the history's first page or the blame's lines with empty gutters, `done` the
  stream's end; a refused blame and the reflog: `first` = `done`).
- `menu-built <row|badge|sidebar> <ms>` (`sidebar`: a sidebar ref's menu, built when it opens), `shift-range <ms>` (later words are `key=value` extras), `restore-scroll <ms>
  misses=<n>` (the anchor lookups that missed the log's index), `find-index <ms>` (the find bar's main-actor part) and
  `find-index-build <commits> <ms>` (its build off the main actor), `scroll-page <ms> rows=<n>` (the cells one scroll
  step made).
- `log-freed <commits> <ms>`: an old log storage let go off the main thread (a storage whose commits a newer one
  shares logs its full count too, though only its rows are freed).
- `index-desync <hash>`: a published log's `commitIndex` maps a sampled commit (or a ref tip) to another commit, or
  misses it; nothing when consistent.
- `row-draw <diff|blame> <ms> len=<chars>`: a diff or blame row over 10,000 characters built and drawn.
- `conflict-load <ms>` (from `select conflict <path>` to its editor) and `conflict-tick <ms>` (from a tick to Output
  showing it); `editor-colour load|key <ms> runs=<n>` and `editor-key <ms>` (the editor's colouring and a key's edit).
- `http <METHOD> <route> <start-ms> <end-ms> <status>`: a code host request; the route keeps fixed API words and masks
  every other segment as `:x` (no host, query, token or name); status 0 when no answer came.
- `content pr <n> first` (the Conversation first shows after a load) and `content pr <n> action <kind> settled` (an
  action's re-fetch ended; missing when no re-fetch started or a newer load replaced it).
- `main-stall <ms>` (one decimal): the main-stall watchdog (`App/Support/MainStallWatchdog.swift`, DEBUG and
  `HISTQ_PERF` builds, so the measurement build too). A dedicated thread keeps one ping in flight on the main queue,
  sent 16 ms after the previous one ran; a ping that waits 100 ms or more is logged when it runs, that is when the
  stall ends, so the stall began at `t − ms`. It under-reads a stall by 0–16 ms (the ping goes out after the sleep). A
  ping sent after the thread's own sleep overslept by 50 ms or more is dropped: the machine was loaded, not the main
  thread.
- `ui-step <step> <i>`: a `-HistqUIWalk` step about to run (logged first, so a stall it causes ends after it).

Each run prints one row: `<scenario> <run> | <end> | exercised: … | front app: unchanged (…) | <stats>`. `exercised`
says the operation really ran (a write's `op-click` and its `op-end`, `fail` for the two failing scenarios). Any other
front app is a warning: someone switched apps meanwhile, or the launch came to front. The stats, in ms from the click:

- Reads: `clicks` = timed selects; `F`, `content`, `settled` = min/median/max over the run's clicks of the first
  reaction (placeholder, info card, content or `tab-shown`), of the content of that selection and of the last line
  before the next click; `git/click` and `serial/click` = git processes per click and their serial time (the union of
  their intervals); `sig` = processes ended by a signal (a cancelled read); `spinner` when a load took long enough to
  show one; `frame-max` = the longest main-thread gap after a tab switch; `tail-same reread` = status, ref or log
  processes of a revisited tab whose repo did not change (0 is right); `walk` = the walk's wall time. A tab click's
  `content` is the `content commits <repo>` line of the repo its `tab-shown <i> <repo>` names, logged when a layout
  becomes shown (on revisits too, never for a graph that appears while its tab is hidden); a window without it has no
  `content` (older logs logged it on every rebuild, so their numbers still compare). A window keeps the last 4 shown
  tabs alive: switching back to one rebuilds nothing, so a revisit window has no `content sidebar` or
  `content overview`.
- `focus` (`tabs`, `tabs-ignored`, `tabs-tracked`): `pass` when each `select tab <i>` is followed, before the next
  click, by `tab-shown <i> <repo>` and exactly one `focus <repo> <kind>` naming that repo (`WindowModel.focusShownTab`
  logs it once per switch; `kind` is where the keyboard went: `search`, `diff`, `blame`, `graph` or `none`, the
  window itself); `fail(tab <i> at <t>: …)` names the first bad switch: no `tab-shown`, no focus line, a focus
  line of another repo, or more than one. A diff or blame table that takes the focus when it mounts in the shown tab
  logs `focus <repo> diff|blame` too, which counts as a second line in a switch window.
- Writes: `op <kind> ok|fail`, `F` (the first `op-feedback` and which one), `pre` (`op-start` − `op-click`), `end`,
  `settled`, `O1` = `end` minus the main git command (named in brackets: `checkout`, `commit`, `stash`, `rebase`,
  `fetch`, `fetch` + `merge` or `rebase` for a pull, `push`), `O2` = `op-settled` − `op-end`, `O3` = the first
  `graph-reload` after `op-end`, `git` = count / total / serial ms from the click on, `unacc` = `op-end` − `op-start`
  minus the serial git time inside it, `top` = the 3 costliest verbs (`<verb>*<count>:<ms>`).
- `proof` (`outside-edit`, `file-wip`, `tabs`): `pass(<ms>)` when the outside change was read: a watcher `refresh`, a
  `refresh-read` and a `git status` of that repo, then the graph's reload (the WIP row appeared) or, for `file-wip`, a
  new `file-load` of the open file; in `tabs` the hidden repo holds its refresh until it is shown, so after its
  `select tab`: a `git status` of that repo, a `refresh-read`, then `log-start` or `log-again synthetic` and the log's
  `graph-reload` (the switch's own `graph-reload` does not count); the second number is the time from the watcher's
  `refresh` line (in `tabs`, from the `select tab`), the first one from the edit is an upper bound (the edit is timed by
  the last log line before it, up to 1 s early in `outside-edit`); `fail(no …)` names what is missing.
- Pull requests: `action <name> ok ->reloaded` (from the action's answer to the reloaded page), `mergeable lines` and
  the gaps between the re-asks.
- Extra scenarios, the line their later gate reads (min/median/max over the run, `(n=…)`): `first`, `done`, `n` of
  `tool-load` (`history-*`, `blame-deep`; `history-close` adds `tool-load lines` and `log signal`, its `git log`
  processes ended by a signal), `menu-built`, `shift-range` (its first number), `restore-scroll` and `misses`,
  `find-index` and `find-index-build`, `scroll-page` and `rows`, `colour-load`, `colour-key`, `colour-last-key` and
  `editor-key`, `conflict-load` and `conflict-tick`, `row-draw diff` / `row-draw blame`; `index-desync=<n>` when any.
  `files-50k`, `diff-2mb*` and `long-line` also get the reads' columns (`content` per file click). An extra scenario
  whose walk ended without its line is NOT EXERCISED.
- Pull request opens (`pr-open*`), per `select pr` click: `open` (the first) or `revisit`, `first` = `content pr <n>
  first` from the click, `depth` = the serial depth (the longest chain of `http` intervals one after the other, each
  starting at or after the previous one's end, among those that started after the click and ended before `first`),
  `http=<before first>/<until the next click>`, `files-gap` = `content pr <n> files loaded` minus the end of the last
  files request before it, and (first open) `routes` = count per `<METHOD> <route>`.
- Thread actions (`pr-reply`, `pr-resolve`, `pr-react`): `after-action http=<n> settled=<ms> routes=…`, the `http`
  lines that started at or after the action's answer, up to its `settled` line (`settled` in ms after the answer).
- Main-thread stalls, on every row: `stall-max` (0 without a stall), `n>=100`, `n>=250`, `gate-cand` (the count of
  stalls >= 234 ms: a 250 ms stall may read as low as 234), `launch-stall-max` (the largest stall that began in the
  launch window), `later-stall-max` (the largest that began at or after the launch window's end), `driven-stall-max`
  (the largest that began inside the span the harness drove: the first `ui-step` to `walk done` for a `-HistqUIWalk`
  run, else the first `walk start` to `walk done` for `-HistqMenuWalk` and the other walks, else the first `select
  palette` or `select file search` to the run's end for `palette-refs` and `file-search-50k`, else the first `refresh` line
  with a `refs` scope in `refresh.log` (the app's mark of the refresh it starts) at or after the first `refs-edit`
  anchor in the `.meta` file to the run's end for `refs-refresh` (the anchor itself can precede a post-load stall still
  running); `-` without any of those),
  `launch-end` and `gate=PASS|FAIL`, then each stall as `stall start=<t − ms> ms=<ms> after=<the last other line at or
  before its start>`. The go/skip verdict ("a stall >= 100 ms outside launch") and the keep/revert rule (`stall-max` <
  100 or down >= 20%) read `driven-stall-max` when it is there, else `later-stall-max` (which also holds a post-load
  stall that no driven step caused, as the many-refs log's last stall before a walk starts). The launch
  window ends at the earliest of the first `walk start`, the first `op-click`, the harness's first outside edit (`edit` /
  `refs-edit` in the `.meta` file), the first `content log-complete` and the first driven palette or file-search line
  (`select palette`, `palette frame open`, `select file search`, `placeholder file search`: `palette-refs` and
  `file-search-50k` have no `walk start`); with none of those, at the run's end (other `select` lines do not end it: a
  `-HistqSelect` seam logs one within the first second). A run FAILs when any stall is >= 250 ms (launch included) or any stall that began after the launch
  window is >= 100 ms. Read and write windows also get their own `stall-max` (the largest stall that began inside
  them); `main-stall` and `ui-step` lines never count toward `settled`.
- The `.meta` file records `commit-graph <repo> yes|no` for each repo copy, and `exercised <verdict>` (the run's
  `exercised: …` or `NOT EXERCISED (…)` check).

`scripts/perf-ux-stats.py build/qa/perf/ux/results/<label>` prints the tables over all runs of a label (min, median,
p90 and max per metric; reads split into first visits and revisits, files by size, tabs into first visits, revisits
and the two windows after the outside change, each with its git verbs per repo); `scripts/perf-ux-stats.py <scenario> <timing.log>…` does the same for
some logs, and `--row <scenario> <timing.log>` prints one run's row. Each scenario's table ends with the stall columns
(over runs), each run's stall line and stalls, and `stall-gate PASS|FAIL`: PASS when its best run passes (the minimum
over runs, as for the other numbers), with the count of failed runs, so an outlier stays visible. A run whose `.meta`
verdict is `NOT EXERCISED`, or whose `end` result is not `ok*`, is listed as `run <name>: NOT EXERCISED` and counted as
failed, but left out of the gate, the stall columns over runs and the windows' `stall-max` (results without an `exercised` line are all counted).

## Screenshots

`scripts/shot.sh <out.png> [--keep-state] [--wait <s>] [repo paths...] [-- app args...]` launches the Debug app (build
it first) and captures its window. Set `HISTQ_APP` to use a built `Histq.app` from elsewhere (a QA VM has no project).

```sh
scripts/shot.sh build/qa/shots/graph.png build/qa/fx/graph
scripts/shot.sh build/qa/shots/terminal.png build/qa/fx/graph -- -HistqOpenTerminal YES
# Resolve a conflicting pull request: manually, then (after rebuilding the fixtures) with AI.
scripts/shot.sh build/qa/shots/pr-resolve.png --wait 10 build/qa/fx/conflict-pr -- -HistqGitHubStub YES \
  -HistqSelect pr:1 -HistqPRMergeable false -HistqPRAction resolve-manual
scripts/shot.sh build/qa/shots/pr-resolve-ai.png --wait 10 build/qa/fx/conflict-pr -- -HistqGitHubStub YES \
  -HistqSelect pr:1 -HistqPRMergeable false -HistqAIStub YES -HistqKeychain memory -HistqAI pr-resolve-ai
```

A Resolve run leaves `conflict-pr` on `feature` in the middle of a merge: run `scripts/make-fixtures.sh build/qa/fx`
again before the next one.

- **Background only**: `open -g` and `-HistqBackground YES`, so the app never activates and its window is never key.
  Shots show an inactive window (grey traffic lights).
- **Isolated state**: every run passes `-HistqStateDir build/qa/state`; the folder and the QA preferences suite
  (`com.math2it.histq.qa`) are wiped first unless you pass `--keep-state`.
- It waits for the window, then `--wait` seconds (default 1.5), and captures it with `screencapture -l` (the Terminal
  needs the Screen Recording permission). It quits only the instance it started.

## Timing logs

The click-first rule (a click selects at once, the detail shows a placeholder, then its content) is checked with
timings. In a state-dir run, Debug builds append `<ms since launch> <event> <detail>` lines to
`build/qa/state/timing.log` (watcher refreshes go to `refresh.log`). Events:

- `open`, `select`, `placeholder`, `spinner` (only when a load takes over about 150 ms) and `content` (for every
  select; `content log-complete <n>` when the whole history is laid out; `content branch-map <commits> <ms>` when the
  faded branch labels are computed, `content branch-map cancelled <ms>` when a newer one replaced them; `content
  log-reload incremental <new commits> <ms> env=<ms> stashes=<ms> tips=<ms> delta=<ms> concat=<ms> index=<ms>
  layout=<ms>` (the read's steps, the status's wait counted in `env`) or `content log-reload full <ms>` when a change
  reloads the log).
- Log reloads: `log-start <generation> incremental|full` when a log load starts; `log-again synthetic|worktree` when a
  finished load starts another load or a worktree-row layout; `log-publish <ms>` for the main-actor work after a load;
  `branch-map-start <log generation>` when a branch attribution starts; `refresh-read <ms>` when a refresh has read
  the status and refs; `graph-reload <generation> <ms>` when the graph table reloads for a new generation; `mem
  footprint=<MB> peak=<MB>` after every `log-complete`.
- `file-load <path> env=<ms> size=<ms> diff=<ms> rows=<ms>`: the steps of a commit file's diff read (a click, or the
  prefetch of a file history's neighbouring rows).
- `content-info` (a commit's info card is on screen; its files may still load) and `layout <detail> <state>
  filesTop=<y> filesBottom=<y> panelBottom=<y>` (the Files card edges, for `placeholder`, `pending` or `loaded`).
- `find <query> matches=<m> current=<n> commit=<sha>` (Cmd-F search), `graph-col` (the graph column fitted to its
  lanes), `columns`, `toolbar`, `click`, `dblclick`, `zoom` and `walk` (from the DEBUG arguments below).

Read the file right after a `scripts/shot.sh` run (which wipes the state dir first): each `select` line must have a
`placeholder` line, or for a commit of the log a `content-info` line, then a `content` line. Over a
`-HistqSelectWalk` in a Debug build, `content-info` comes a median of at most 16 ms after `select` (p95 at most 33 ms),
a commit selected again (or prefetched) shows its `content` with a p95 of at most 33 ms, and a commit of the log never
logs `placeholder` or `spinner`. A commit with many files can take two frames in Debug; Release is faster.

## DEBUG launch arguments

Debug builds read these; Release ignores them. With `scripts/shot.sh`, put them after `--`. Always pass
`-HistqStateDir`: Debug and Release share the bundle id `com.math2it.histq`, so a run would otherwise use your real
state. Outcomes go to `timing.log` or `operations.txt` in the state dir. Exact behavior: `grep -rn '"-Histq' App`.

| Argument | What it does |
| --- | --- |
| `-HistqStateDir <dir>` | Keeps files, logs and session state in `<dir>`; uses the QA preferences suite and Keychain service. |
| `-HistqBackground YES` | Never activates the app; windows stay behind others and are never key. |
| `-HistqSelect <kind>[:<value>]` | Selects at launch through the click path: `tab:<n>`, `wip`, `commit:<sha>`, `commits:<sha>,<sha\|wip>` (full shas), `branch:<name>`, `file:<path>`, `conflict:<path>`, `edit:<path>` (the WIP file in the editor's Edit tab), `commitfile:<sha>:<path>`, `settings:<section>`, `sidebar:<tab>`, `pr:<n>`, `issue:<n>`, `prbadge:<branch>`, `submodule:<path>` (a Submodules card row). |
| `-HistqSelectWalk <n>[,<ms>]` | Selects the first n commits `ms` apart (default 250), walks back up, then logs `walk done`. |
| `-HistqHistoryWalk <n>[,<ms>]` | With `-HistqSelect history:<path>`: clicks the first n history rows `ms` apart (default 250), walks back up, then logs `walk done`. |
| `-HistqSelectAfter <path>` | Then selects that WIP file (with or without `-HistqResolve`), to drive the conflict editor's leave prompt. |
| `-HistqWindowSize <w>x<h>` / `-HistqTabbedWindows <n>` | Size of new windows; spreads the repositories over n native-tab windows. |
| `-HistqTabPosition left\|top` / `-HistqAvatarMode real\|generated\|initials\|colored` / `-HistqLayout classic\|stacked\|columns\|focus` | Overrides the preference. |
| `-HistqGraphWidth <pt>` / `-HistqRefColumnWidth <pt>` | Graph column width as a border drag would set it (logs `graph-col`); Branch / Tag column width. |
| `-HistqDensityAfter <density>` | Switches the row density about 2 s after launch, as the Settings picker does (logs `graph-cells`). |
| `-HistqColumnDrag <column>:<dx>` | Drags the border right of `message` or `author` by dx points; logs `columns`. |
| `-HistqFind "<query>[;next\|prev...]"` / `-HistqFindEarly YES` | Opens the Cmd-F search, types the query, runs each step; `FindEarly` starts on the log's first page. |
| `-HistqDoubleClick toolbar\|toolbargap\|tabrow` | Double-clicks that window row; logs `click`, `dblclick` and `zoom`. |
| `-HistqToolbarFrames YES` | Logs the repo and branch dropdowns' frames (`toolbar`). |
| `-HistqOpenPalette "<query>"` / `-HistqPaletteRun` | Opens the command palette with that query once the selected repo tab's refs, status, whole log, worktrees and launch detail (its files) are read, then 1 s more (a stall starting by then delays it until it ends; up to about 30 s of waiting, then it opens anyway); runs its first row. |
| `-HistqPaletteType "<text>"` (with `-HistqOpenPalette`) | Opens the palette, types `<text>` one letter at a time, then closes and opens it 3 more times; logs `palette snapshot`, `palette rank` and `palette frame <step> max=<ms> over16=<ms>` (the main thread's holds) to `timing.log`. Not with `-HistqPaletteDown` or `-HistqPaletteRun`. |
| `-HistqPaletteDown "<n>[ <text>]"` (with `-HistqOpenPalette`) | Presses Down `n` times in the palette, then types `text`, for a shot of the scrolled highlight. |
| `-HistqFileSearch "<query>"` | Types that query in the File History…, Blame… or Edit File… modal when it opens (`-HistqOpenPalette "File History" -HistqPaletteRun`). |
| `-HistqFileSearchPick YES` | With `-HistqFileSearch`, picks the first ranked row once the files are read, as Return does; logs `filesearch pick <path>` to `operations.txt`, or `filesearch pick: no row for <query>`. |
| `-HistqOpenTerminal YES` | Opens the terminal drawer with each repository tab and starts its shell. |
| `-HistqShowHidden YES` | The Local, Remote and Tags cards list their hidden rows (dimmed), as their header's eye button does. |
| `-HistqSaveWorkspace <path>` | Once the launch's windows are open, Save Workspace As… to `<path>` from the front window, without a panel. |
| `-HistqCloseWorkspace <name>` | Once the launch's windows are open, Close Workspace on the open workspace with that name. |
| `-HistqMoveTab <from>:<tab>:<to>` | Once the launch's windows are restored and the profiles read, Move Tab to Window: tab `<tab>` (offset in that window's tabs) of window `<from>` to window `<to>` (window offsets in the app's window list: after a restore, the Untitled windows first, then each workspace's), without selecting it first. `operations.txt` gets `move-tab <spec>: moved`, `refused <reason>` or `bad indices`. |
| `-HistqImportProfiles YES` | When a workspace opens with the offer to import its missing profiles, presses Import about 1 s after the sheet shows. |
| `-HistqTerminalProbe <repo>` / `-HistqTerminalSettingsProbe <spec>` | Probes a repo's terminal (its shell, identity and environment) or the Settings › Terminal preferences. |
| `-HistqHTMLProbe YES` | Snapshots every GitHub HTML view (`html-<n>.png`) and logs its size. |
| `-HistqSlotProbe YES` | Outlines the pull request and issue pages' overlay slots in red and logs `slot-probe <id> html <x,y,w,h> overlay <x,y,w,h> delta <d>` after each measurement; 3 s after the first, the window widens by 400 pt for a pass at another width. Stub only. |
| `-HistqScrollProbe YES` | Wheels 120 px over the first GitHub page, then over an avatar and the first reply row (when the page has one), logging `scroll-probe outer <before>-><after>` for each, then scrolls the column to its end. Not with `-HistqHTMLProbe`. Stub only. |
| `-HistqKeychain memory` / `-HistqKeychainSelfTest memory\|login` | In-memory Keychain; a Keychain round trip to `keychain-selftest.txt`. |
| `-HistqRun "<menu>\|<item>[;;<next>...]"` | Runs context-menu items by title, accepting confirmations. Menus include `local:<name>`, `remote:<name>`, `tag:<name>` (`tag:v1.0\|Hide`), `badge:<local\|remote\|tag>:<name>` (a graph badge's menu), `wipfile:<path>` (a WIP file's Stash Changes, Edit File (`wipfile:<path>\|Edit File`) and, when untracked, its Ignore entries: `wipfile:<path>\|Ignore <name>`, `wipfile:<path>\|Exclude Locally\|Ignore <name>`), `stashfile:<sha>:<path>` (a tracked file of a stash, full sha), `repo` (the toolbar repo menu's repository actions: `repo\|Optimize Repository…`, `repo\|Show Reflog`), `reflog:<sha>` (a reflog entry's menu, full sha), `submodule:<path>` (a submodule row's menu: `submodule:vendor/moved\|Update`) and `submodules` (the Submodules card's menu: `submodules\|Update All`); a submodule root waits for the submodule list. Fixture copies only. |
| `-HistqShow "<menu>\|<item>"` / `-HistqFormName "<name>"` | Opens one item's confirmation or form; fills and submits the form. |
| `-HistqWorktreeFolder "<parent>"` | With `-HistqFormName`, fills and submits the Add Worktree form. |
| `-HistqCommit "<message>"` | Commits the staged changes through the WIP panel. |
| `-HistqStageLines <n>,<m>` | Selects those changed lines in the first stageable diff. |
| `-HistqResolve A1,B2,AB3[,<step>]` | Ticks sides of conflicts 1, 2, 3...; steps: `save`, `save-output`, `save-chunks`, `reset`, `keep`, `delete`, `leave-save`, `leave-save-output`, `dontsave`, `cancel`; `repeat=<n>` ticks then unticks side A of conflict 1 n times (timing, "UX latency benchmark"). |
| `-HistqEditorRun "<step>[;;<step>...]"` | With `-HistqSelect edit:<path>`: once the editor shows its text, runs each step and logs its outcome to `operations.txt`: `append:<text>` (typed at the end through the text view; `\n` is a newline), `insert:<line>:<text>` (typed the same way at the start of 1-based line `<line>`, clamped to the file: `insert <line>:<text> at line <landed>`), `save` (`saved`, `blocked` or `failed`), `leave:<path>` (selects that WIP file: `prompt` or `no-prompt`), `answer:save\|discard\|cancel` (the leave prompt's button; then `answer <x>: open=<path> …`), `wait-file:<name>` (`waiting <name>`, then `go <name>` once `<name>` exists in the state dir, or `timeout` after 10 s: make the outside change, then `touch` it), `reload` / `keepmine` (the disk notice's buttons: `reloaded`; `saved`, `failed` or `skipped` without a change on disk), `wait-refresh` (a status refresh and its disk check, 10 s at most: `reloaded`, `diskChange modified`, `diskChange deleted`, `unchanged` or `timeout`) and `state` (after 500 ms: `editor open <path> shows=<edit\|diff> dirty=<yes\|no>` or `editor closed`); then `done`. Fixture copies only. |
| `-HistqOperation continue\|abort\|skip` | Presses the operation banner's button. |
| `-HistqOpenRebase <rev>` / `-HistqOpenSquash "<rev>,<rev>"` / `-HistqStartRebase` | Opens the interactive rebase or squash sheet; starts it. |
| `-HistqRewordRow <n>` | With `-HistqOpenRebase`, switches row n (1-based) to Reword once the sheet has loaded. |
| `-HistqExpandMessage YES` | With `-HistqSelect commit:<sha>`, shows the commit card with its message expanded (Show More). |
| `-HistqEditMessage open\|save:<summary>` | With `-HistqSelect commit:<sha>`, presses the commit card's Edit button once (HEAD: the inline editor; an older commit: the rebase sheet with that row on Reword); `save:` also sets the summary and presses Update Message. |
| `-HistqUndo <n>` / `-HistqRedo <n>` / `-HistqLogUndo` | Runs n undos, then n redos; logs the Undo button's state. |
| `-HistqFakeUpdate` | Shows the toolbar's Update button (version 9.9.9) without Sparkle; a click does nothing. |
| `-HistqSparkle` | Starts Sparkle in a Debug build (off by default: Debug and Release share the bundle id, so a Debug build would download the release). Not with `-HistqStateDir` or `-HistqBackground YES`, which keep it off. |
| `-HistqOnboarding off\|auto\|<step>\|tour\|tour:<stop>` | How the onboarding starts at launch: `off` never shows it, `auto` evaluates the real first-run gate even in state-dir mode, `<step>` opens the card on that step (`welcome`, `git`, `profile`, `github`, `clone` (shown only when GitHub is connected; otherwise the next step opens), `ai`, `tabPosition`, `layout`, `avatars`, `rowHeight`, `laneColors`, `fadeWorktrees`, `tour`, `finish`), `tour` opens the tour at its first stop and `tour:<stop>` at that stop; an unknown value is ignored. The onboarding never shows by itself in a launch with `-HistqStateDir` (except with `auto`) or with repo paths. |
| `-HistqSpotlight <target>` | Shows the onboarding's spotlight over every window on one target (`sync`, `repoMenu`, `branchMenu`, `profile`, `workspaceMenu`, `history`, `branchActions`, `terminal`, `search`, or a content target such as `graph`), with a sample popover and without the onboarding: the rest of the window is dimmed, the toolbar dims its other items and blocks clicks. Return or Esc ends it. A toolbar target without a view (before macOS 26, or with `--force-fallbacks`) anchors the popover to the toolbar band, no ring. |
| `-HistqGitHubStub YES` / `-HistqGitHubFakeLogin <login>` | Canned pull request and issue data, without GitHub; a fake connected account (with `-HistqKeychain memory`). |
| `-HistqHostingStubKind gitlab` | With `-HistqGitHubStub YES`: the PRs tab and the details get the same canned data in GitLab's shapes through the GitLab client (`stub/stub` on gitlab.com: merge request !1, issue #2), so the GitLab wording and mapping show without GitLab. `-HistqPRAction` and `-HistqPRMergeable` work with it. Stub only. |
| `-HistqHostingStubKind bitbucket` | With `-HistqGitHubStub YES`: the PRs tab and the details get Bitbucket's 2.0 shapes through the Bitbucket client (`stub/stub` on bitbucket.org: pull request #1 from the same repository, #2 from a fork, whose Checkout Locally is unavailable). Reads only: actions answer 404. Stub only. |
| `-HistqGitHubFakeTokens YES` | With `-HistqKeychain memory`: a fake token for every account of every profile in `profiles.json`, on its own host, so Settings › Integrations shows each one connected. |
| `-HistqDisconnectHost <host>` | With `-HistqGitHubFakeTokens YES`: then disconnects the accounts on `<host>` as Disconnect does. |
| `-HistqAIStubAnswer <file.json>` | With `-HistqAIStub YES`: every AI answer is `{"answer": "…", "reason": "…"}` from the file (reason optional) instead of the canned text; for website screenshots. |
| `-HistqPRTab commits\|files\|checks` | The tab a pull request opens on. |
| `-HistqPRAction <action>` / `-HistqIssueAction <action>` | Runs a pull request or issue action once, without confirmation. `-HistqPRAction reply` posts "QA reply" to the first review thread, `resolve` resolves the first unresolved thread and `unresolve` unresolves the first resolved one. `resolve-manual` clicks Resolve manually in the merge box of a pull request with conflicts (needs `-HistqPRMergeable false`) once it can start, and logs `content resolve pr <n> manual stopped <N>\|clean\|failed\|refused <reason>` in `timing.log` (`refused busy\|in-progress\|dirty` when another operation, a stopped one or uncommitted changes showed up after the click; `refused diverged` when the local head branch has commits that `<remote>/<head>` lacks; one only behind is fast-forwarded first). Stub only. |
| `-HistqPRMergeable true\|false\|null` | Whether the stub's PR #1 merges: `true` (default, `clean`), `false` (conflicts, `dirty`) or `null` (GitHub still checking, `unknown`; the detail asks again up to 3 times, 3 s apart, and logs `pr 1 mergeable <value>` in `timing.log` for each answer). Stub only. |
| `-HistqPRStubComments <n>` | The stub's PR #1 gets n generated comments (up to 600, a minute apart, every third with a long line of code) instead of one, for a conversation longer than the panel. Stub only. |
| `-HistqOpenCreatePR <branch>` / `-HistqCreatePRSubmit YES` | Opens the Create Pull Request form; fills and submits it. Stub only. |
| `-HistqGenerateKey` | Opens Generate Key in Settings › SSH. |
| `-HistqAIStub YES\|error` | Answers AI requests locally (or with HTTP 401), never reaching the network; logs each request's data block labels as `blocks [<label>, ...]` in `ai.log` (labels only, never content). A chat request gets a short Markdown answer (a heading, a list and a code block); one that offers `git_log` and holds no tool result yet first gets one `git_log` call (`{"max_count":3}`) on the provider's wire (native tool calls for OpenAI, Anthropic and xAI; the text protocol's fenced `tool` block for Gemini and Custom) and logs `stub tool-call git_log`; the chat runs it, shows a tool row and the next request gets the answer. |
| `-HistqAI <hook>[,amend][,apply\|,cancel][,regenerate][,undo][,close-tab\|,close-window]` | Clicks one AI button: `generate`, `explain-wip`, `explain`, `explain-conflict`, `resolve`, `resolve-all`, `improve-message`, `pr-describe`, `pr-resolve-ai`, `catch-up-selection`, `catch-up`, `test`, `load-models` or `save-key`. `catch-up-selection` clicks Catch Up in the selection panel (2+ selected commits); `catch-up` presses the Catch Up sheet's Summarize (or Send Anyway) once it can send, after logging `catch-up commits=<n> bytes=<context UTF-8 bytes> tokens=<estimate>` in `ai.log`. `save-key` (with `-HistqKeychain memory`) removes the active provider's key, saves the fake one through Save and logs `key saved <provider>` or `key not saved <provider>: <why>` in `ai.log`. `improve-message` clicks Improve on the reword row (see `-HistqRewordRow`). `pr-describe` clicks Generate in the Create Pull Request form (needs `-HistqOpenCreatePR` and `-HistqGitHubStub YES`). `pr-resolve-ai` clicks Resolve with AI in the merge box of a pull request with conflicts (needs `-HistqGitHubStub YES`, `-HistqSelect pr:1` and `-HistqPRMergeable false`): `timing.log` gets `content resolve pr <n> ai stopped <N>`, then `select ai resolve-all` as Suggest All starts in the first conflicted file that both sides still have (UU or AA), and `ai.log` gets `batch finished ok=<n> failed=<m>`. `generate,amend` turns Amend on and clicks Generate Message once the last message has loaded. `regenerate` clicks Regenerate once after the first answer and logs `regenerate` in `ai.log`. `resolve-all` (Suggest All) logs `batch finished ok=<n> failed=<m>` once the batch ends; with `apply` it clicks Apply N and logs `apply-batch regions [...]`, and `undo` then does Undo AI and logs `unresolved <a>-><b>`. `close-tab` (another tab must stay open) or `close-window` closes the card's tab or window as soon as the card opens, while the job still reads its content (`resolve-all`: while the batch runs), as Cmd-W would, and logs a `close-tab …` or `close-window …` line; no stub request may follow. When AI is set up but the named hook's button is unavailable, `ai.log` gets `unavailable <hook>: <reason>` once per reason. Each single-card `apply` also logs `form-open <logName> <true\|false>` (whether the rebase or pull request form is still shown). `explain`, `explain-wip` and `explain-conflict` open in the tab's AI chat: there `cancel` stops the turn as soon as the first words show and logs `cancel <logName> after reply chars <n>`, and `close-tab` / `close-window` close right after the click (before the context is sent) and log `close-tab chat <hook> …` / `close-window chat <hook> …`; each chat turn logs `chat finished ai <logName> chars <n>` (or `chat failed …`). Stub only. |
| `-HistqAIChatSend "<text>"` | With `-HistqAIStub YES`: once the first chat answer finishes, puts `text` in the chat's draft and sends it (once per launch); `ai.log` gets `chat-send "<text>"` and `timing.log` `select ai chat-send` then `content ai chat-send`. |
| `-HistqAIStubTool '<name> <json>'` | With `-HistqAIStub YES`: a chat request that offers tools and holds no tool result yet gets a call of `<name>` with the JSON arguments instead of `git_log` (e.g. `'propose_setting_change {"setting":"row_height","value":"compact"}'`), on the provider's wire; `ai.log` gets `stub tool-call <name>`, and the next request gets the answer. |
| `-HistqAIChatAsk "<text>"` | With `-HistqAIStub YES`: expands the first tab's AI chat and, once the AI is ready, asks `text` as a follow-up (`chat-ask "<text>"` in `ai.log`), once per launch; `""` only expands the card. |
| `-HistqAIChatCard apply\|cancel\|show` | With `-HistqAIStub YES`: as soon as the first proposed setting's entry appears, applies or cancels it as its card's button would (once per launch); `show` reveals the first settings entry's row in Settings as its Show / Open in Settings button would (`setting reveal <path>` in `ai.log`). `ai.log` gets `setting proposed <id> <value>` for each proposal, then `setting applied <id> <old>-><new>` (raw values; `setting apply refused <id>` when the catalog no longer allows it) or `setting cancelled <id>`. Apply writes the QA preferences suite: delete the key after the run. |

Workspace QA (background, own state dir): make two or three `git init` repos with a commit next to a folder, open them
as Untitled tabs, then relaunch with `-HistqSaveWorkspace <folder>/w.histqws`. The file is mode `600` with
relative tab `path`s, and `session.json` lists it under `workspaces` with `open: true` and no Untitled window. Kill and
relaunch: the file's `shasum` stays the same (opening never rewrites it). `-HistqCloseWorkspace w` stores its layout with
`open: false`. A tab whose profile id is not in the state's `profiles.json` refuses `-HistqCommit` (`fail commit` in
`operations.txt`); `-HistqImportProfiles YES` accepts the import sheet. `kill` skips quit-time writes, so ⌘Q checks are
manual.

AI chat QA (background, own state dir, `-HistqAIStub YES -HistqKeychain memory`): `-HistqAI explain` (with
`-HistqSelect commit:<sha>`), `explain-wip` or `explain-conflict` opens the tab's chat; `ai.log` gets
`stub tool-call git_log`, the tool row shows, then the answer streams and `chat finished ai <logName> chars <n>`
follows, and `timing.log` gets `select`, `placeholder` and `content` for `ai <logName>`. Add `-HistqAIChatSend "<text>"`
for a follow-up, or `,cancel`, `,close-tab` or `,close-window` to the hook. `-aiChatReadsRepository NO` turns Settings ›
AI "Let the chat read the repository" off for the run: the chat offers only the settings tools, so no
`stub tool-call git_log` line and no git tool row.

## Project layout

- `App/`: the macOS app (SwiftUI and AppKit, UI only). `App/GlassStyle.swift` holds the design tokens.
- `Packages/HistqCore/`: a Foundation-only package with everything that is not UI (git, parsing, graph layout, diffs,
  three-way merge, profiles, the GitHub and AI clients), tested in `Packages/HistqCore/Tests/HistqCoreTests`.
- `scripts/`: `make-fixtures.sh`, `shot.sh`, `check-build-parity.sh` and the release scripts.
- `assets/`: the logo artwork. `build/` and `docs/` are git-ignored.

## Commit style

One-line conventional commits: `<type>(<scope>): <summary>`, for example `fix(graph): keep the selection on refresh`.
Types: `feat`, `fix`, `docs`, `style`, `refactor`, `test`, `chore`. No body.

## Update feed

- **Feed:** `SUFeedURL` is `https://histq.coprimal.dev/appcast.xml`, served by GitHub Pages through `.github/workflows/pages.yml` (Settings > Pages > Source = "GitHub Actions") and a Cloudflare CNAME `histq` → `coprimal.github.io` (DNS only). Its source is the root `appcast.xml` on `main`; the workflow deploys it with `website/` on every push that changes either.
- **Old address:** `histq.dinhanhthi.com` (the site's first host) answers with a 301 to the same path on `histq.coprimal.dev`, through a Cloudflare redirect rule and a proxied `histq` record in the `dinhanhthi.com` zone. Keep both.
- **Never:** move or rename the root `appcast.xml`, change the Pages source, remove the custom domain, or create or fork a repo named `dinhanhthi/Histq` (it would take over the old GitHub redirects).
- **Website re-render:** the site generator (`render.py`) rewrites `.github/workflows/pages.yml` from its template, which has no appcast lines while the site's version source is `github`. After a re-render, put back the `appcast.xml` path trigger and the `cp appcast.xml _site/appcast.xml` step (`git diff .github/workflows/pages.yml`), or the next deploy drops the feed.
- **Feed check:** `curl -sI https://histq.coprimal.dev/appcast.xml` shows HTTP 200 without `location`, and `curl -s https://histq.coprimal.dev/appcast.xml | cmp - appcast.xml` prints nothing.

## Releasing

Releases are maintainer-only: built, signed, notarized and published from the maintainer's Mac with `scripts/`.

## License

By contributing, you agree that your contributions are licensed under the [GNU GPL v3.0](LICENSE).
