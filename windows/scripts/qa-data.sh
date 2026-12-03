#!/usr/bin/env bash
# Data and checks for the Windows QA runs (the phase 5 spike, the M2 exit), run on the Mac.
#
# Usage:
#   windows/scripts/qa-data.sh fixtures [out] [name...]
#       With names (graph, big-200k, diff, images, wip, limits, endings, stash, ops; an fx- prefix and a .zip suffix are dropped), builds and zips
#       only those, into [out]. Without, builds scripts/make-fixtures.sh's repos (--big 200000 --portable) in a temp folder and zips the graph fixture
#       and the 200k-commit one into [out] (default ~/Downloads/HistqQA-data): fx-graph.zip (folder graph) and
#       fx-big-200k.zip (folder big-200k), each unzipped into C:\HistqQA\fx in the VM. The graph fixture also gets
#       slash-named refs for the sidebar's folder tree, at existing commits outside series' own (no new rows, and
#       hiding series still hides its 5 commits): branches topic/a and topic/b/c, tag release/1.0 (a "feature/..."
#       folder can't sit beside its existing branch feature in git). It also builds fx-diff.zip (folder diff, made here
#       with a fixed identity and fixed dates, so its commits are the same on every run): HEAD rewrites 2,500 lines of
#       the 5,000-line src/Big.cs (blocks of 5 changed lines, 5 apart, one of them over 3,000 characters long for the
#       wrap check), which git shows as one 7,499-row hunk; it also edits README.md and adds src/Small.cs. The diff
#       scroll gate opens it with -HistqOpenFile HEAD:src/Big.cs -HistqDiffScrollProbe 10. And fx-images.zip (folder
#       images, made the same way): HEAD changes images/logo.png, images/photo.jpg, images/icon.gif and
#       images/badge.webp (120 x 80 px each, before and after; the bytes are embedded below, so no image tool is needed)
#       and the binary data/blob.bin, and adds images/huge.png (4,100 x 2 px, over the 4,096 px cap) and
#       images/photo.heic (an HEIF header only), which show "no preview". Open them with -HistqOpenFile HEAD:<path>.
#       And fx-wip.zip (folder wip, for the write checks: stage, commit, amend, discard, ignore), made the same way, with
#       user.name/user.email and core.autocrlf=true in its own .git/config: HEAD's message has a multi-line body with a
#       U+202E (right-to-left override) kept raw; the working tree has unstaged changes (src/app.txt, an LF file with
#       lines 2 and 5 changed, and crlf.txt, a CRLF file whose blob is LF through autocrlf, with lines 2 and 4 changed),
#       staged ones (notes.txt modified, staged-new.txt added) and untracked files (untracked.txt, build.tmp,
#       logs/debug.log). -HistqStageFileProbe src/app.txt stages one file; -HistqStageLineProbe src/app.txt:2 (or
#       crlf.txt:2) stages one line of two, and the M3 exit run edits HEAD's subject and checks the body stays the same.
#       And fx-limits.zip (folder limits, for the blame's size and binary notices), made the same way, with
#       user.name/user.email in its own .git/config: HEAD commits big.txt (2,200,000 bytes of text, over the 2 MiB
#       cap), image.png (8 x 8 px) and readme.txt; the working tree has image.png modified (another valid PNG), so it
#       shows in the WIP row. A symlink can't travel in a zip: the VM run makes one to readme.txt itself.
#       And fx-endings.zip (folder endings, for the editor gate's line endings), made the same way, with
#       user.name/user.email in its own .git/config: HEAD commits README.md only; the working tree has these files
#       untracked (so they show as WIP rows), each "first", "second", "third" with LF breaks but for its own kind:
#       crlf-bom.txt (a UTF-8 BOM, CRLF breaks, no final newline), lf.txt (LF, a final newline), mixed.txt (one CRLF),
#       lone-cr.txt (one lone CR), ls.txt (one U+2028), nel.txt (one U+0085), vt.txt (one VT, 0x0B) and ff.txt (one FF,
#       0x0C). The editor gate opens each with -HistqEditorRun <file>:<steps>; its 2 MB file is fx-big-file's
#       Sources/Big.swift (perf-fixtures).
#       And fx-stash.zip (folder stash, for the stash checks), made the same way, with user.name/user.email and
#       core.autocrlf=false in its own .git/config: HEAD changes line 2 of file.txt one way, its one stash (stash@{0},
#       "Change line 2") another way, so a pop stops on file.txt's conflict and keeps the stash (checked on a copy
#       here); the working tree is clean. The VM's -HistqOpRun "stash-pop;state" reads the toast and the state after.
#       And fx-ops.zip (folder ops, for the local operations' UI checks), made the same way, with user.name/user.email
#       and core.autocrlf=false in its own .git/config. HEAD is main; its one change is app.txt's line 6, unstaged.
#       Branches: other (line 2 of app.txt changed, so checking it out is refused over the dirty app.txt and an
#       auto-stash re-applies cleanly), unmerged (2 commits not in main: Delete Anyway), ff-target (main's first
#       commit, 4 behind main: fast-forward), conflict (merging it into main stops on conflict.txt), feature (tracks
#       origin/feature: 1 ahead, 2 behind) and feature-behind (tracks origin/feature: 0 ahead, 2 behind); main tracks
#       origin/main (equal). Tags: pick-stops (a commit off main; cherry-picking it stops on pick.txt) and
#       revert-stops (a commit in main whose line a later main commit changes; reverting it stops on revert.txt).
#       Only other touches app.txt. The remote origin is a bare repo inside the fixture, .git/origin.git, with the
#       relative URL .git/origin.git (git resolves it from the worktree's top), so the unzipped folder should need no
#       fix-up (checked here on a moved copy, from the top and from a subfolder). Every case is checked here on a copy
#       of the finished fixture (dirty app.txt included).
#   windows/scripts/qa-data.sh perf-fixtures [out]
#       The perf gates' fixtures (not part of "fixtures"; long: the 1M build takes minutes), each zip skipped when it is
#       already in [out] (default ~/Downloads/HistqQA-data): fx-big-1m.zip (folder big-1m: scripts/make-fixtures.sh
#       --big 1000000 --portable, src/f1.txt changed in every 97th commit, with a commit-graph written as the Mac's
#       big-cg), and from --perf-extra fx-deep-file.zip (folder deep-file: src/Engine.swift, 20,000 lines changed by
#       5,000 commits, renamed from src/OldEngine.swift) and fx-big-file.zip (folder big-file: Sources/Big.swift,
#       2,000,000 bytes). The file history gate runs -HistqToolWalk history:src/f1.txt on big-1m, the blame gate
#       -HistqToolWalk blame:src/Engine.swift on deep-file.
#   windows/scripts/qa-data.sh check-tool <tool-walk.json> <limitMs>
#       Checks a -HistqToolWalk output: ok, and medianFirstRowsMs <= limitMs (an integer; 160 for the file history
#       gate). Prints each run's firstRowsMs, doneMs, chunksDoneMs (a blame) and rows, then PASS or FAIL; exits 1 on
#       FAIL.
#   windows/scripts/qa-data.sh check-ssh <ssh.json> [<ssh-connect.json>]
#       Checks a -HistqSshProbe output: ok, ssh, ssh-keygen and ssh-keyscan resolved to Windows' own OpenSSH
#       (System32\OpenSSH) and GIT_SSH_COMMAND running that ssh, the histq-qa key generated with an ed25519 public key
#       line, its access list owner-only (inheritance off, only the current user), a second generate refused with
#       KeyExists, at least one scanned host key line, trusted into the probe's known_hosts, and the scan's trust into
#       the copy with a bogus changed key refused with KeyChanged and that copy unchanged. With the
#       -HistqSshProbeConnect output too (same name): ok and ssh's exit code 0. Prints PASS or FAIL per check (INFO: the
#       public key, fingerprints, ssh's stderr tail); exits 1 on any FAIL.
#   windows/scripts/qa-data.sh check-oprun <op-run.json>
#       Checks a -HistqOpRun output's undo and redo of each op. Its steps must start with "state", then each op
#       (commit, amend, edit-message, stage <path>, unstage <path>, discard <path>, stash-save, stash-apply, stash-pop,
#       stash-drop, checkout <ref> [as <local>] [stash|carry], branch-create <name> [<from>] [checkout],
#       branch-rename <old> <new>, branch-delete <name> [force], tag-create <name> [<at> [message...]],
#       tag-delete <name>, reset <soft|mixed|hard> <rev>, merge <rev> [ff|ff-only|no-ff], rebase <upstream> [stash],
#       pick <rev> [<mainline>], revert <rev> [<mainline>], continue, skip) followed by "state;undo;state;redo;state";
#       the state before an op is the state step before it (the last group's final state). For each op: its three
#       steps "ok", the op changed the state, the state after its undo equals the state before it, and the state after
#       its redo equals the state after it: HEAD and the branch it points to (headRef), the index tree (an index with
#       conflicts fails), the operation in progress, the worktree hashes, refs/heads and refs/tags exactly (created,
#       renamed and deleted ones too) with each branch's upstream (an output without headRef, operation or upstream
#       compares them as none); the stash list as a set of hashes, and refs/stash unless the stash a stash step took
#       was not the newest (undoing a drop or a pop stores it again on top, as on the Mac). Outside a group: a merge,
#       rebase, pick, revert, continue or skip that stops (its next "state" has an operation in progress) has no undo
#       pair of its own and prints STOP (read its toast, operation and conflicted paths in the json); the continue or
#       skip group that completes it is checked against the state before the stopped op (undo takes the whole
#       operation back), and "abort;state" after it must restore that state (PASS or FAIL); "resolve <path>
#       <ours|theirs>" there prints INFO. A step that is false and changes nothing (next "state" equal to the one
#       before; a conflicted index aside) is a PASS refusal (a diverged ff or ff-only merge, a rebase over a dirty
#       tree, a continue with conflicted paths left). ff, abort and resolve are not journaled: never put them in a
#       group (an undo there undoes the op before); a successful ff prints INFO. Prints PASS or FAIL per op (a
#       continue, abort or skip with no stop before it, any other step outside a group, a stop left open, or nothing
#       checked is a FAIL); exits 1 on any FAIL. op-run.json's own "ok" is false whenever a step is false (an expected
#       stop or refusal too): this check is the verdict. E.g.
#       "state;commit;state;undo;state;redo;state;stage src/app.txt;state;undo;state;redo;state", or on fx-ops
#       "state;merge conflict;state;continue;state;resolve conflict.txt theirs;continue;state;undo;state;redo;state"
#       and "state;merge conflict;state;abort;state".
#   windows/scripts/qa-data.sh remote-ssh
#       Prints the VM steps that point a fresh fx-ops copy's origin at the sshd localhost remote
#       ssh://<user>@localhost/C:/HistqQA/remote.git (git remote set-url), make that bare remote (a remote-only tag, a
#       branch deleted there), run -HistqOpRun's fetch steps with -HistqSshKey, and clean up (phase 1 Results: sshd on
#       loopback, Git's bash as DefaultShell, the key in administrators_authorized_keys). Changes nothing itself.
#   windows/scripts/qa-data.sh check-fetch <op-run.json> [--remote <name>] [--pruned <branch>] [--tag <tag>]
#       [--expect-error <step>=<Type>]...
#       Checks a -HistqOpRun output's fetch steps (fetch-all [prune], fetch <remote> [prune], fetch-tag <remote> <tag>,
#       remote-tags <remote>, bg-fetch [prune]). <name> defaults to origin. --pruned: a "fetch-all prune" step had
#       refs/remotes/<name>/<branch> before and not after (the branch the orchestrator deleted on the remote). --tag: a
#       "fetch-tag <name> <tag>" step had no refs/tags/<tag> before and has it after (put it before every other fetch
#       step: a plain fetch follows the remote's tags). Every bg-fetch step not expected to fail returned a non-empty
#       tag list for <name>. --expect-error <step>=<Type> (a step's first word, an error type such as
#       BackgroundFetchError, GitError, NetworkTokenWithheld or a RemoteFetchFailure's cause): each such step must fail
#       with that type and leave refs/remotes and refs/tags as they were (e.g. a copy with http.proxy in its own config,
#       not background-fetched: --expect-error bg-fetch=BackgroundFetchError). Any other step that is not "ok", or a
#       run error, is a FAIL. Prints PASS or FAIL per check (INFO: each step's result, errors and tag counts); FAIL when
#       nothing was checked; exits 1 on any FAIL. op-run.json's own "ok" is false whenever a step is false (an expected
#       failure too): this check is the verdict.
#   windows/scripts/qa-data.sh check-autofetch <autofetch.json> [--pulled <ref> <hash>] [--pruned <ref>]
#       [--rescheduled <prefValue>] [--stopped]
#       Checks a -HistqAutoFetchSeconds run's Probes/autofetch.json (a list of schedule and tick events, each with its
#       tab's folder name and UTC time). <ref> is a full ref name (refs/remotes/origin/main, refs/tags/v1) or a
#       remote branch's short name (origin/main). --pulled: a tick that ran had <ref> at another object (or none)
#       before and at <hash> (full, or a prefix of 7+ characters) after. --pruned: a tick that ran had <ref> before and
#       not after. --rescheduled: a "started" schedule event with that pref value came after an earlier schedule event
#       of the same tab (a change of the interval, not the launch), its period the flag's seconds when given, else the
#       minutes. --stopped: a tab's last schedule event is "stopped" and none of its ticks started after it. Every tick
#       that ran must have no errorKind and no refsError. Prints PASS or FAIL per check (INFO: each event); FAIL when
#       nothing was checked; exits 1 on any FAIL, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-hints <op-run.json> [--expect <step>=<kind>[,trust]]...
#       Grades the failure hints of a -HistqOpRun output's fetch steps (the steps run on their own GitOperations, so
#       op-run.json records, from the same exception, what the app's failure toast would show: failureKinds, hint,
#       trustOffered, trustHost). <step> is a step's whole text ("fetch origin") or its first word ("fetch-all"); every
#       step it matches is graded. <kind> is one of the step's failureKinds: a GitError kind (HostKey for an unknown
#       host key, Auth, Timeout, Other, ...), HostKeyChanged (a changed key), a withheld token's reason (NoAccount,
#       RepoNetworkConfig, SubmoduleRecursion, RemoteGroup), a RemoteFetchFailure's per-remote cause kind, or an error
#       type without a kind (BackgroundFetchError). For each such step: it failed ("false") with that kind, its hint is
#       present and not empty (not checked for bg-fetch, which the app only logs, or for Other and BackgroundFetchError,
#       which have no hint), and Trust Host... is offered exactly when
#       ",trust" is given. Every step whose kinds hold HostKeyChanged must not offer it (",trust" with HostKeyChanged is
#       a bad argument). Prints PASS or FAIL per check (INFO: each step's result, kinds, hint, trust offer and host);
#       FAIL when an expected step is missing, on a run error, or when nothing was checked; exits 1 on any FAIL, 2 on
#       bad arguments.
#       The phase 9 ssh scenario (VM; the sshd setup of "remote-ssh" steps 1-3, and step 4's key (histq-qa-p9) and
#       its authorized_keys line only: its known_hosts append is skipped, so the loopback host's lines are NOT in the
#       real known_hosts; step 5's BatchMode ls-remote then fails until the host is trusted, so confirm the setup only
#       after 1's trust):
#         1. Unknown host: run the app on a fresh fx-ops copy with
#              -HistqSshKey C:\Users\<user>\.ssh\histq-qa-p9 -HistqOpRun "fetch origin;fetch-all"
#            then: qa-data.sh check-hints op-run.json --expect "fetch origin=HostKey,trust" --expect fetch-all=HostKey,trust
#            (the host-key hint, Trust Host... offered). Trust it without clicks: -HistqTrustHost localhost (or the
#            name phase 1 recorded, [name]:port for another port) on its own state folder, then
#              qa-data.sh check-trust trust-host.json --trusted
#            and the op-run again: check-fetch op-run.json (the retry fetches).
#         2. Changed key: ssh-keygen -R <host>, then add a line "<host> ssh-ed25519 <another key>" to the real
#            known_hosts, <another key> a valid ed25519 blob that is not the host's (e.g. the second field of
#            histq-qa-p9.pub: a made-up string may be skipped by ssh, which then reports HostKey, not a changed key);
#            the op-run again, then
#              qa-data.sh check-hints op-run.json --expect "fetch origin=HostKeyChanged" --expect fetch-all=HostKeyChanged
#            (the changed-key hint, no trust offer); -HistqTrustHost <host> then
#              qa-data.sh check-trust trust-host.json --refused KeyChanged
#            (refused, known_hosts unchanged: nothing written).
#         3. Sign-in refused: the host's real key trusted again (ssh-keygen -R <host>, then -HistqTrustHost <host>), the
#            key's line removed from administrators_authorized_keys; the op-run again, then
#              qa-data.sh check-hints op-run.json --expect fetch-all=Auth
#            (the auth hint, no trust offer).
#         Real clicks still check the toast's Trust Host... action and the dialog (phase 9's Phase verify). Clean up:
#         ssh-keygen -R <host> (the real known_hosts), the key pair and its authorized_keys line, the copies, no git.exe
#         left, (admin) Stop-Service sshd.
#   windows/scripts/qa-data.sh check-trust <trust-host.json> [--trusted|--refused <kind>]
#       Grades a -HistqTrustHost output (Probes/trust-host.json). --trusted (the default): ok and trusted, no
#       errorKind, and at least one scanned key, each with a type and a SHA256: fingerprint. --refused <kind> (a
#       HostKeyTrustErrorKind such as KeyChanged, NoKeys, ToolNotFound, InvalidHost, InvalidPort, or GitError.<kind>):
#       not trusted, errorKind <kind>, known_hosts unchanged when the trust step failed, and for KeyChanged the scanned
#       keys kept (with SHA256: fingerprints) and the failed step "trust". Prints PASS or FAIL per check (INFO: the host,
#       each key's type and fingerprint, the error); exits 1 on any FAIL, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-push <push.json>
#       Grades a -HistqPushProbe output (Probes/push.json; the probe pushes a new commit of a fresh fx-ops copy to its
#       ssh:// origin with the seeded profile, through the hook it wrote, then a stale lease). Checks: ok and no error;
#       the profile found and origin's push URL the one given; the seeded Histq/qa.<profile id>.localhost credential
#       present, the gate's decision for the push exactly OtherUrl (withheld: not Attach, and not NoToken or
#       LookupFailed, which would never compare the canary's host) while the control https://localhost URL gets Attach
#       holding the canary; pushed (shas full hex: remoteAfterPush == pushedSha != remoteBefore); the hook ran and dumped
#       its env, with no canary and no HISTQ_GIT_* variable; the stale lease (leaseSha == remoteBefore, rewrittenSha
#       another commit) refused as NonFastForward with the remote ref unchanged (remoteAfterLease == pushedSha); the
#       credential gone afterwards (no cleanup Win32 error); and no "histq-qa-canary" text anywhere in the file. A
#       missing field is a FAIL. Prints PASS or FAIL per check (INFO: the failed step, error, kinds, the ssh key flag);
#       FAIL when nothing was checked or the file is not a JSON object; exits 1 on any FAIL, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-toasts <toasts.json>
#       Grades a -HistqToastProbe <name> output (Probes/toasts.json; run the app alone with the flag on a repo tab, e.g.
#       -HistqOpen on a fresh fx-ops copy; nothing is written to the repo). -HistqStateDir <dir> is required: the probe
#       sets the ToastLevel preference (restoring it after) and refuses to run on the real %APPDATA%\Histq. Checks: ok
#       and no error; exactly 3 running-status runs, each (an operation started as a click starts it): done, its title
#       in the footer in the click's turn and in the first frame (titleFrame 1), no spinner at the click, SpinnerDelay
#       150 ms and the spinner first drawn after 150-700 ms, the status hidden once it ended. For the levels "all" and
#       "errors" (each applied, the pointer never holding the timers): a success, a failure, a warning and an action
#       card, each recorded once and raised with its kind and title (the failure's "<operation> failed"); under "errors"
#       the success has no card, every other card is shown and drawn as its kind (icon colour); a success closes by
#       itself after 2.7-4.5 s, a failure or a warning after 5.7-7.5 s; the action card has its button and is still up
#       after 6.5 s; the failure has its hint and a Copy button whose text (built by the card's own Copy builder from a
#       seeded https://qa:<password>@host/qa.git/ stderr line) holds the title and the host, and no URL userinfo; the
#       warning its detail and no Copy. The repo tab closed: its cards (at least one before) all gone, its layout
#       closed, the tab gone. And no seeded password text anywhere in the file. A missing field is a FAIL. Prints PASS
#       or FAIL per check (INFO: timings, kinds, titles, the error); FAIL when nothing was checked or the file is not a
#       JSON object; exits 1 on any FAIL, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-rows <fixture> <rows.json>
#       Compares the app's -HistqRowsProbe output with git log of the same fixture on the Mac (LogReader's arguments,
#       date order): the first rows.json count of commits (50 by default), hash and parents in order, refs as an
#       unordered set of full ref names (HEAD only when detached; the symbolic refs/remotes/*/HEAD and the refs the log
#       excludes left out). Prints MATCH, or each difference; exits 1 on any. For the graph fixture, <fixture> must be
#       the graph folder unzipped from the same fx-graph.zip the VM ran (an older zip lacks its folder-tree refs).
#   windows/scripts/qa-data.sh check-scroll <scroll.json|diffscroll.json>
#       The scroll checks of "check" on a repo tab's -HistqScrollProbe output (scroll.json), or on an open file's
#       -HistqDiffScrollProbe output (diffscroll.json, the same fields): its run conditions and the frame-time
#       thresholds (median 17.5, p95 33.4, max 100, draw p95 8 ms).
#   windows/scripts/qa-data.sh dump <n> [out]
#       Builds scripts/make-fixtures.sh's big repo with <n> commits in a temp folder (outside the checkout, deleted
#       afterwards) and writes its history with LogReader's exact git log arguments (date order, the app's default):
#       NUL-terminated records, to [out] or ~/Downloads/HistqQA-data/big-<n>.log (big-1m.log for 1000000).
#       Prints the record count. The VM parses the file with LogParser, so it needs no git.
#   windows/scripts/qa-data.sh check <spike.json> [n]
#       Compares the harness's spike.json with the phase 5 gate thresholds (parsedCommits == n, default 1000000) and
#       the scroll probe's run conditions (drawCount >= 0.9 * frameCount, wheelStepsSent == 200, scrollSeconds >= 10).
#       Prints PASS/FAIL per check, then the probe's diagnostic fields (INFO, not checked); exits 1 on any FAIL.
#       With "probes": "skipped" (an interactive -HistqScrollProbe 0 run) only the load checks run.
#   windows/scripts/qa-data.sh exit-m4-plan [results-dir]
#       Prints the M4 exit run's probe runs (default results-dir ~/Downloads/HistqQA-probes/m4-exit): the fixtures to
#       build and copy, then for each run its fixture, the PowerShell text that unzips a fresh copy, empties its own
#       -HistqStateDir (C:\HistqQA\state\m4-exit-<name>) and runs the CI build with its flags (-HistqOpen
#       C:\HistqQA\exit\<name>\<folder>), the copy of its Probes\<probe>.json to <results-dir>/<name>.json and its
#       crash.log check; then which run covers each journal kind (UndoJournal.Kind) and what is not checked here.
#   windows/scripts/qa-data.sh exit-m4 <results-dir>
#       Checks the M4 exit run's probe files in <results-dir>, named <name>.json as exit-m4-plan names them:
#       tool-history.json (check-tool 160: the file history gate on big-1m), tool-blame.json (check-tool 100: the blame
#       gate on deep-file), tool-reflog.json (ok, every run with entries; no gate), author-filter.json (the graph plus a
#       commit by other@histq.invalid: ok, claims, other rows dimmed), focus-line.json (ok, the line has commits),
#       editor-recolour.json (big-file: every key timed, median keyToColoursMs <= 350, as the phase 6 gate),
#       editor-save-endings.json (crlf-bom.txt with "Q" typed at line 2 and saved: the file on disk is exactly the BOM,
#       CRLF breaks and no final newline, by length and sha256, and equals the editor's text) and op-run-<name>.json
#       (check-oprun: one undo and redo of every journal kind but am and resolve). Each file must record the planned
#       spec (an editor run: path and steps; the focus-line file records only the resolved hash, printed as INFO). Prints each check's lines, PASS or FAIL per run and a summary; exits 1
#       on any FAIL or missing file.
#   windows/scripts/qa-data.sh exit-m5-plan [results-dir]
#       Prints the M5 exit run for Windows VM 2 (default results-dir ~/Downloads/HistqQA-probes/m5-exit): the setup
#       (admin: Start-Service sshd; a fresh bare C:\HistqQA\remote.git cloned from fx-ops' origin with tag
#       qa-remote-only added and branch feature deleted; the key histq-qa-m5x by ssh-keygen in the VM, its .pub
#       appended to administrators_authorized_keys on a line of its own; a real known_hosts and known_hosts.old set
#       aside, with a marker in C:\HistqQA\exit that the cleanup restores them from), then the probe runs in the order
#       their VM state needs (unknown host, trusted, changed key, key no longer authorized): ssh and ssh-connect
#       (check-ssh), network (the -HistqNetEnvProbe run), credential, hints-unknown (check-hints HostKey,trust), trust-host (check-trust --trusted),
#       fetch and fetch-proxy (check-fetch), autofetch (check-autofetch --pulled --pruned), profile-commit (a seeded
#       profile with SSH signing), hints-changed (HostKeyChanged), trust-changed (check-trust --refused KeyChanged) and
#       hints-auth (Auth). For each: its needs, admin line, PowerShell launch (fresh fx-ops or fx-wip copy, emptied
#       C:\HistqQA\state\m5-exit-<name>, seeded profiles.json / preferences.json where needed), the copy of its probe
#       file to <results-dir>/<name>.json and its crash.log check. Then the cleanup and what is checked by hand: real
#       clicks (phase 8 fetch and Tags, phase 9 Trust Host, Generate Key), the signed commit's verify-commit, the CI
#       probes, the exit-m4 perf gates again with auto-fetch off and with -HistqAutoFetchSeconds 20, no prompt window,
#       credential, key or process left, du before and after, sshd stopped. A results-dir that is empty, /, $HOME
#       or holds a single quote is refused (exit 2); its First line removes only this plan's file names.
#   windows/scripts/qa-data.sh exit-m5 <results-dir>
#       Checks the M5 exit run's files in <results-dir>, named as exit-m5-plan names them: ssh.json, ssh-connect.json,
#       network.json (the net env probe's file, copied to that name in the VM: the Mac's shell guard blocks its
#       own name), credential.json, hints-unknown.json, trust-host.json, fetch.json, fetch-proxy.json,
#       autofetch.json with autofetch-pulled.txt, profile-commit.json, hints-changed.json, trust-changed.json and
#       hints-auth.json. A folder holding any other file (but .DS_Store, a WARN) is refused, nothing graded: a stale
#       file is never graded. Each file must record the planned spec (name, host or op-run steps). Prints each check's
#       lines, PASS or FAIL per run and a summary; exits 1 on any FAIL, missing file or refused folder, 2 on bad
#       arguments.
#   windows/scripts/qa-data.sh exit-m6-plan [results-dir]
#       Prints the M6 exit run for Windows VM 2 (default results-dir ~/Downloads/HistqQA-probes/m6-exit): the setup
#       (du of C:\HistqQA; admin: Start-Service sshd; the real known_hosts and known_hosts.old set aside behind a marker
#       in C:\HistqQA\m6-exit, the key histq-qa-m6x by ssh-keygen in the VM, localhost scanned into a fresh real
#       known_hosts; admin: its .pub appended to administrators_authorized_keys; an ls-remote over ssh that must work and
#       a refusal line recording git's exit code for file transport not from the user, then exit 0), then every probe
#       run, each in its own root C:\HistqQA\m6-exit\<name> (a fresh fx-ops copy with its own bare remotes) and emptied
#       state folder C:\HistqQA\state\m6-exit-<name> (preferences.json with auto-fetch off, profiles.json with profile
#       QA M6 and the key where git over ssh uses the tab's profile, both by [IO.File]::WriteAllText): push
#       (-HistqPushProbe, G1 over sshd), clone-ssh and clone-local (-HistqCloneProbe, a folder with a space),
#       clonedialog (-HistqCloneDialogProbe over ssh with a submodule), submodules (-HistqSubmoduleProbe), the op-runs
#       op-run-submodules (list, update over ssh, remove, a file-transport add refused by git), op-run-pull
#       (fetch-refspec, pull fastForwardOnly, pull-branch, prune-if-deleted pruned and kept), op-run-remotes (add,
#       rename, set URL, a bad name refused, set-upstream, remove), op-run-remote-writes (push-mirror, push-tag,
#       delete-remote-tag, delete-remote-branch, rename-remote-branch, delete-both), op-run-tree (worktree add with a
#       space, remove, prune, checkout-file, apply-patch) and op-run-am (am of a 2-mail series, undo, redo), sync
#       (-HistqSyncProbe), worktree (-HistqWorktreeProbe), patch (-HistqPatchProbe), toasts (-HistqToastProbe), and
#       exit-m4's perf gates again with -HistqAutoFetchSeconds 20 (perf-history, perf-blame, perf-recolour). For each:
#       its needs, PowerShell launch, the copy of its probe file to <results-dir>/<name>.json and its crash.log check.
#       Then the real-click session's launch, the cleanup (admin: the key's authorized_keys line dropped, sshd stopped;
#       the key, known_hosts restored from the marker, roots, state folders, this run's build and Downloads copies
#       removed; crash.log, Histq/ credentials and git, ssh, askpass processes listed; du) and what is checked by hand
#       (CI rows, real clicks, regression, no prompt or credential left). A results-dir that is empty, /, $HOME or
#       holds a single quote is refused (exit 2); its First line removes only this plan's file names.
#   windows/scripts/qa-data.sh exit-m6 <results-dir>
#       Checks the M6 exit run's files in <results-dir>, named <name>.json as exit-m6-plan names them, with the probes'
#       own field names: push (the planned name, check-push), toasts (the name, check-toasts), clone-ssh and
#       clone-local (cloned, HEAD the remote's, the folder with a space, the ssh one with the QA key and no user in the
#       URL shown), clonedialog (cloned over ssh into a tab with its submodule checked out, no URL userinfo shown from a
#       failing clone, the cancel step when not skipped), submodules (follows with auto-update on, stays with it off,
#       the preference restored), sync (pull ff-only, push, the rejected push's hint, fetch, the lease push, a new
#       branch with its upstream, the running status in the click's frame), worktree (added, opened, merged and undone
#       there, removed, its tab closed), patch (copy, save, apply as 2 commits, undo, redo, the am banner, abort), the
#       op-runs (each planned step's result and its refs, remotes, remote refs, worktrees, files, submodules or journal
#       before and after; op-run-am with check-oprun too) and the perf runs (check-tool 160 / 100, the recolour median
#       350). Each probe's own failed list must be empty and ok, exit 0 and its preconditions hold. A folder holding
#       any other file (but .DS_Store, a WARN) is refused, nothing graded: a stale file is never graded. Prints each
#       check's lines, PASS or FAIL per run and "exit-m6: PASS|FAIL, n of m passed"; exits 1 on any FAIL, missing file
#       or refused folder, 2 on bad arguments.
set -euo pipefail

die() { echo "qa-data: $*" >&2; exit 1; }
usage() {
  echo "usage: qa-data.sh fixtures [out] [name...] | perf-fixtures [out] | check-tool <tool-walk.json> <limitMs>" \
    "| check-ssh <ssh.json> [<ssh-connect.json>] | check-oprun <op-run.json> | remote-ssh" \
    "| check-fetch <op-run.json> [--remote <name>] [--pruned <branch>] [--tag <tag>] [--expect-error <step>=<Type>]..." \
    "| check-autofetch <autofetch.json> [--pulled <ref> <hash>] [--pruned <ref>] [--rescheduled <prefValue>] [--stopped]" \
    "| check-hints <op-run.json> [--expect <step>=<kind>[,trust]]... | check-trust <trust-host.json> [--trusted|--refused <kind>]" \
    "| check-push <push.json> | check-toasts <toasts.json>" \
    "| check-rows <fixture> <rows.json> | check-scroll <scroll.json|diffscroll.json> | dump <n> [out]" \
    "| check <spike.json> [n] | exit-m4 <results-dir> | exit-m4-plan [results-dir]" \
    "| exit-m5 <results-dir> | exit-m5-plan [results-dir] | exit-m6 <results-dir> | exit-m6-plan [results-dir]" >&2
  exit 2
}

repo_root="$(cd "$(dirname "$0")/../.." && pwd -P)"

# The temp folder of the running command, deleted on exit; empty until a command makes one.
qa_tmp=""
trap 'if [ -n "$qa_tmp" ]; then rm -rf "$qa_tmp"; fi' EXIT

# LogReader.Arguments (windows/src/Histq.Core/Read/LogReader.cs) with --topo-order swapped for --date-order, as
# LogReader.ArgumentsFor does for Order.Date. Keep in sync with LogReader.cs.
log_args=(
  log -z --exclude=refs/stash '--exclude=refs/notes/*' '--exclude=refs/prefetch/*'
  '--exclude=refs/remotes/*/HEAD' --all
  --date-order
  '--format=%H%x1f%P%x1f%at%x1f%ct%x1f%an%x1f%ae%x1f%cn%x1f%ce%x1f%s%x1f%b'
)

is_count() { case "$1" in '' | *[!0-9]*) return 1 ;; esac; [ "$1" -gt 0 ]; }
# has_word <word> <space-separated list>
has_word() { case " $2 " in *" $1 "*) return 0 ;; esac; return 1; }

# zip_fixture <folder> <zip>: the folder zipped (as its own top folder) through a .partial file; prints the zip.
zip_fixture() {
  rm -f "$2.partial"
  ditto -c -k --norsrc --noextattr --keepParent "$1" "$2.partial"
  mv "$2.partial" "$2"
  echo "$2"
}

dump() {
  [ $# -ge 1 ] && [ $# -le 2 ] || usage
  local n="$1"
  is_count "$n" || die "<n> must be a positive number"
  local name="big-$n.log"
  [ "$n" != 1000000 ] || name="big-1m.log"
  local out="${2:-$HOME/Downloads/HistqQA-data/$name}"
  mkdir -p "$(dirname "$out")"

  # Global, so the EXIT trap still sees it after the function returns.
  qa_tmp="$(mktemp -d "${TMPDIR:-/tmp}/histq-qa-data.XXXXXX")"
  "$repo_root/scripts/make-fixtures.sh" "$qa_tmp/fixtures" --big "$n" --portable >/dev/null

  # The read environment's settings that change log output: no user or system config, UTF-8 output, no signatures.
  (
    cd "$qa_tmp/fixtures/big"
    env GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 \
      GIT_CONFIG_COUNT=2 \
      GIT_CONFIG_KEY_0=i18n.logOutputEncoding GIT_CONFIG_VALUE_0=UTF-8 \
      GIT_CONFIG_KEY_1=log.showSignature GIT_CONFIG_VALUE_1=false \
      git "${log_args[@]}"
  ) >"$out.partial"
  mv "$out.partial" "$out"

  local count
  count="$(LC_ALL=C tr -cd '\000' <"$out" | wc -c | tr -d ' ')"
  echo "$count records in $out"
  [ "$count" -eq "$n" ] || die "expected $n records, got $count"
}

fixtures() {
  local out="${1:-$HOME/Downloads/HistqQA-data}"
  [ $# -eq 0 ] || shift
  local all="graph big-200k diff images wip limits endings stash ops" names="" name
  for name in "$@"; do
    name="${name#fx-}"
    name="${name%.zip}"
    has_word "$name" "$all" || die "unknown fixture '$name' (graph, big-200k, diff, images, wip, limits, endings, stash or ops)"
    names="$names $name"
  done
  [ -n "$names" ] || names="$all"
  mkdir -p "$out"
  qa_tmp="$(mktemp -d "${TMPDIR:-/tmp}/histq-qa-fixtures.XXXXXX")"
  if has_word big-200k "$names"; then
    "$repo_root/scripts/make-fixtures.sh" "$qa_tmp/fx" --big 200000 --portable >/dev/null
    mv "$qa_tmp/fx/big" "$qa_tmp/fx/big-200k"
  elif has_word graph "$names"; then
    "$repo_root/scripts/make-fixtures.sh" "$qa_tmp/fx" --portable >/dev/null
  fi
  if has_word graph "$names"; then
    # The sidebar's folder tree (topic > a, topic > b > c; release > 1.0), at commits other refs keep anyway (none of
    # series' own, which hiding series must still hide).
    local graph=(env GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 git -C "$qa_tmp/fx/graph")
    "${graph[@]}" branch topic/a feature~1
    "${graph[@]}" branch topic/b/c v0.1
    "${graph[@]}" tag release/1.0 'v1.0^{commit}'
  fi
  if has_word diff "$names"; then diff_fixture "$qa_tmp/fx/diff"; fi
  if has_word images "$names"; then images_fixture "$qa_tmp/fx/images"; fi
  if has_word wip "$names"; then wip_fixture "$qa_tmp/fx/wip"; fi
  if has_word limits "$names"; then limits_fixture "$qa_tmp/fx/limits"; fi
  if has_word endings "$names"; then endings_fixture "$qa_tmp/fx/endings"; fi
  if has_word stash "$names"; then stash_fixture "$qa_tmp/fx/stash"; fi
  if has_word ops "$names"; then ops_fixture "$qa_tmp/fx/ops"; fi
  for name in $all; do
    if has_word "$name" "$names"; then zip_fixture "$qa_tmp/fx/$name" "$out/fx-$name.zip"; fi
  done
}

perf_fixtures() {
  [ $# -le 1 ] || usage
  local out="${1:-$HOME/Downloads/HistqQA-data}"
  local big=0 extra=0 names="" name
  if [ -e "$out/fx-big-1m.zip" ]; then
    echo "$out/fx-big-1m.zip exists: skipped"
  else
    big=1
    names="big-1m"
  fi
  for name in deep-file big-file; do
    if [ -e "$out/fx-$name.zip" ]; then
      echo "$out/fx-$name.zip exists: skipped"
    else
      extra=1
      names="$names $name"
    fi
  done
  [ -n "$names" ] || return 0
  mkdir -p "$out"
  qa_tmp="$(mktemp -d "${TMPDIR:-/tmp}/histq-qa-perf.XXXXXX")"
  set -- "$qa_tmp/fx" --portable
  if [ "$big" -eq 1 ]; then set -- "$@" --big 1000000; fi
  if [ "$extra" -eq 1 ]; then set -- "$@" --perf-extra; fi
  "$repo_root/scripts/make-fixtures.sh" "$@" >/dev/null
  if [ "$big" -eq 1 ]; then
    # As the Mac's big-cg (CONTRIBUTING.md): a commit-graph, git's own maintenance off.
    env GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 git -C "$qa_tmp/fx/big" -c maintenance.auto=false -c gc.auto=0 \
      commit-graph write --reachable
    mv "$qa_tmp/fx/big" "$qa_tmp/fx/big-1m"
  fi
  for name in $names; do
    zip_fixture "$qa_tmp/fx/$name" "$out/fx-$name.zip"
  done
}

check_tool() {
  [ $# -eq 2 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  is_count "$2" || die "<limitMs> must be a positive number"
  python3 -I - "$1" "$2" <<'PY'
import json
import sys

path, limit = sys.argv[1], int(sys.argv[2])
with open(path, encoding="utf-8-sig") as f:
    probe = json.load(f)


def number(value):
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) else None


print(f"INFO  spec: {probe.get('spec')}  measure: {probe.get('measure')}")
for index, run in enumerate(probe.get("runs") or [], 1):
    chunks = f" chunksDoneMs={run['chunksDoneMs']}" if "chunksDoneMs" in run else ""
    print(f"INFO  run {index}: firstRowsMs={run.get('firstRowsMs')} doneMs={run.get('doneMs')}{chunks} rows={run.get('rows')}")
failed = False
if probe.get("ok") is not True:
    print(f"FAIL  ok: {json.dumps(probe.get('ok'))}  error: {probe.get('error')}")
    failed = True
median = number(probe.get("medianFirstRowsMs"))
ok = median is not None and median <= limit
print(f"{'PASS' if ok else 'FAIL'}  medianFirstRowsMs <= {limit}: {json.dumps(probe.get('medianFirstRowsMs'))}")
sys.exit(1 if failed or not ok else 0)
PY
}

check_ssh() {
  [ $# -ge 1 ] && [ $# -le 2 ] || usage
  local file
  for file in "$@"; do
    [ -f "$file" ] || die "no such file: $file"
  done
  python3 -I - "$@" <<'PY'
import json
import sys


def load(path):
    with open(path, encoding="utf-8-sig") as f:
        return json.load(f)


probe = load(sys.argv[1])
connect = load(sys.argv[2]) if len(sys.argv) > 2 else None
failed = False


def grade(ok, label, value):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {label}: {json.dumps(value)}")
    failed |= not ok


def count(value):
    return value if isinstance(value, int) and not isinstance(value, bool) else None


def system32(path, name):
    # GIT_SSH_COMMAND names ssh with forward slashes, the tools' paths have backslashes.
    return isinstance(path, str) and path.replace("\\", "/").lower().endswith(f"/system32/openssh/{name}")


print(f"INFO  name: {probe.get('name')}  host: {probe.get('host')}  key: {probe.get('keyPath')}")
grade(probe.get("ok") is True, "ok", {"ok": probe.get("ok"), "error": probe.get("error")})
tools = probe.get("tools") if isinstance(probe.get("tools"), dict) else {}
for field, name in (("ssh", "ssh.exe"), ("keygen", "ssh-keygen.exe"), ("keyscan", "ssh-keyscan.exe")):
    grade(system32(tools.get(field), name), f"tools.{field} in System32\\OpenSSH", tools.get(field))
command = probe.get("gitSshCommand")
program = command[1:].split("'", 1)[0] if isinstance(command, str) and command.startswith("'") else None
grade(system32(program, "ssh.exe"), "gitSshCommand runs System32 OpenSSH ssh", command)
public = probe.get("publicKey")
grade(probe.get("generated") is True and isinstance(public, str) and public.startswith("ssh-ed25519 "),
      "generated (ed25519 public key)", {"generated": probe.get("generated"), "error": probe.get("generateError")})
print(f"INFO  publicKey: {public}")
grade(probe.get("ownerOnly") is True and probe.get("aclProtected") is True, "ownerOnly (inheritance off)",
      {"ownerOnly": probe.get("ownerOnly"), "aclProtected": probe.get("aclProtected"), "rules": probe.get("aclRules")})
grade(probe.get("secondGenerate") == "KeyExists", "second generate refused (KeyExists)", probe.get("secondGenerate"))
lines = count(probe.get("scanLines"))
grade(lines is not None and lines >= 1, "scan lines >= 1", probe.get("scanLines"))
for key in probe.get("scanKeys") or []:
    print(f"INFO  scanned {key.get('type')} {key.get('fingerprint')}")
known = count(probe.get("knownHostsLines"))
grade(probe.get("trusted") is True and known is not None and known >= 1, "trusted into the probe known_hosts",
      {"trusted": probe.get("trusted"), "knownHostsLines": probe.get("knownHostsLines"),
       "knownHosts": probe.get("knownHosts")})
grade(probe.get("changedTrust") == "KeyChanged", "changed key refused (KeyChanged)", probe.get("changedTrust"))
grade(probe.get("changedFileUnchanged") is True, "changed known_hosts unchanged", probe.get("changedFileUnchanged"))
if connect is not None:
    print(f"INFO  connect: {connect.get('program')} as {connect.get('user')}@{connect.get('host')}")
    print(f"INFO  stderrTail: {connect.get('stderrTail')}")
    grade(connect.get("name") == probe.get("name"), "connect used the same name", connect.get("name"))
    grade(connect.get("ok") is True, "connect ok", {"ok": connect.get("ok"), "error": connect.get("error")})
    grade(count(connect.get("exitCode")) == 0, "connect exit code 0", connect.get("exitCode"))
print("check-ssh: FAIL" if failed else "check-ssh: PASS")
sys.exit(1 if failed else 0)
PY
}

# diff_fixture <dir>: the diff scroll gate's repo (see "fixtures"), with its own HOME, no user or system config, a fixed
# identity and fixed dates (from 2026-01-01 00:00 UTC, as make-fixtures.sh), so it is the same on every run.
diff_fixture() {
  local dir="$1"
  mkdir -p "$dir/src" "$dir.home"
  (
    cd "$dir"
    unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
      GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME
    export HOME="$dir.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
    export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
    export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
    export GIT_CONFIG_COUNT=3 \
      GIT_CONFIG_KEY_0=commit.gpgSign GIT_CONFIG_VALUE_0=false \
      GIT_CONFIG_KEY_1=core.autocrlf GIT_CONFIG_VALUE_1=false \
      GIT_CONFIG_KEY_2=gc.auto GIT_CONFIG_VALUE_2=0
    git init -q
    git symbolic-ref HEAD refs/heads/main
    # big_file <version>: 5,000 lines of C#; version 2 rewrites lines 1-5, 11-15, ... (2,500 lines), line 3 into a
    # 3,000-character string.
    big_file() {
      awk -v version="$1" 'BEGIN {
        long = ""
        for (k = 0; k < 300; k++) long = long "abcdefghij"
        for (i = 1; i <= 5000; i++) {
          changed = version == 2 && (i - 1) % 10 < 5
          if (i % 50 == 0) {
            printf "    // Section %d: values %d to %d\n", i / 50, i - 49, i
          } else if (i == 3) {
            printf "    private const string Long = \"%s%s\";\n", changed ? "v2-" : "", long
          } else if (changed) {
            printf "    internal static string Name%04d(int count) => \"entry-%04d\" + (count * %d + 1).ToString(); // line %d\n", i, i, i % 97, i
          } else {
            printf "    internal static string Name%04d(int count) => \"item-%04d\" + (count * %d).ToString(); // line %d\n", i, i, i % 97, i
          }
        }
      }'
    }
    printf '# Diff fixture\n\nsrc/Big.cs has 5,000 lines.\n' >README.md
    big_file 1 >src/Big.cs
    git add README.md src/Big.cs
    GIT_AUTHOR_DATE="1767229200 +0000" GIT_COMMITTER_DATE="1767229200 +0000" git commit -q -m "Add the big file"
    printf '# Diff fixture\n\nsrc/Big.cs has 5,000 lines; HEAD rewrites 2,500 of them.\n' >README.md
    big_file 2 >src/Big.cs
    printf 'namespace Fixture;\n\ninternal static class Small\n{\n    internal const int Answer = 42;\n}\n' >src/Small.cs
    git add README.md src/Big.cs src/Small.cs
    GIT_AUTHOR_DATE="1767232800 +0000" GIT_COMMITTER_DATE="1767232800 +0000" \
      git commit -q -m "Rewrite 2,500 lines of the big file"
    [ "$(git diff-tree --no-commit-id --numstat HEAD -- src/Big.cs | cut -f1,2)" = "$(printf '2500\t2500')" ] \
      || die "fx-diff: HEAD does not rewrite 2,500 lines of src/Big.cs"
  )
  rm -rf "$dir.home"
}

# images_fixture <dir>: the image diff checks' repo (see "fixtures"), hermetic and fixed like diff_fixture's (own HOME,
# no user or system config, a fixed identity and dates), so its commits are the same on every run. The image bytes were
# made once (PIL: shapes on a transparent background, the JPEG on white) and are embedded here as base64.
images_fixture() {
  local dir="$1"
  mkdir -p "$dir" "$dir.home"
  (
    cd "$dir"
    unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
      GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME
    export HOME="$dir.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
    export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
    export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
    export GIT_CONFIG_COUNT=3 \
      GIT_CONFIG_KEY_0=commit.gpgSign GIT_CONFIG_VALUE_0=false \
      GIT_CONFIG_KEY_1=core.autocrlf GIT_CONFIG_VALUE_1=false \
      GIT_CONFIG_KEY_2=gc.auto GIT_CONFIG_VALUE_2=0
    git init -q
    git symbolic-ref HEAD refs/heads/main
    printf '# Image fixture\n\nBefore and after versions of four image formats and a binary file.\n' >README.md
    image_files 1 "$dir"
    git add README.md images data
    GIT_AUTHOR_DATE="1767236400 +0000" GIT_COMMITTER_DATE="1767236400 +0000" git commit -q -m "Add the images"
    image_files 2 "$dir"
    git add images data
    GIT_AUTHOR_DATE="1767240000 +0000" GIT_COMMITTER_DATE="1767240000 +0000" \
      git commit -q -m "Redraw the images and change the binary file"
    [ "$(git diff-tree --no-commit-id --name-only -r HEAD | tr '\n' ' ')" = \
      "data/blob.bin images/badge.webp images/huge.png images/icon.gif images/logo.png images/photo.heic images/photo.jpg " ] \
      || die "fx-images: HEAD does not change the expected files"
  )
  rm -rf "$dir.home"
}

# wip_fixture <dir>: the write checks' repo (see "fixtures"), hermetic and fixed like diff_fixture's (own HOME, no user or
# system config, a fixed identity and dates), so its commits are the same on every run. Unlike the others it keeps
# core.autocrlf=true in its own config (not forced off), and its identity there too, so a commit made in the VM needs no
# global config. The working tree changes after HEAD are checked against git status as the app reads it.
wip_fixture() {
  local dir="$1"
  mkdir -p "$dir/src" "$dir.home"
  (
    cd "$dir"
    unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
      GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME
    export HOME="$dir.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
    export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
    export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
    # core.safecrlf=false only quiets the LF-to-CRLF warnings while the fixture is made.
    export GIT_CONFIG_COUNT=3 \
      GIT_CONFIG_KEY_0=commit.gpgSign GIT_CONFIG_VALUE_0=false \
      GIT_CONFIG_KEY_1=gc.auto GIT_CONFIG_VALUE_1=0 \
      GIT_CONFIG_KEY_2=core.safecrlf GIT_CONFIG_VALUE_2=false
    git init -q
    git symbolic-ref HEAD refs/heads/main
    git config user.name "Histq QA"
    git config user.email "qa@histq.invalid"
    git config core.autocrlf true
    printf '# WIP fixture\n\nChanges to stage, commit, amend, discard and ignore.\n' >README.md
    printf 'line 1\nline 2\nline 3\nline 4\nline 5\n' >src/app.txt
    printf 'first\r\nsecond\r\nthird\r\nfourth\r\n' >crlf.txt
    printf 'Notes\n\n- one\n' >notes.txt
    git add README.md src/app.txt crlf.txt notes.txt
    GIT_AUTHOR_DATE="1767243600 +0000" GIT_COMMITTER_DATE="1767243600 +0000" git commit -q -m "Add the WIP fixture"
    printf 'line 1\nline 2\nline 3\nline 4\nline 5\nline 6\n' >src/app.txt
    git add src/app.txt
    # The body's second line holds U+202E (bytes e2 80 ae), kept raw by git and by Amend with the message untouched.
    printf 'Extend the app file\n\nThe body has more than one line.\nA bidi override \342\200\256 stays raw here.\nLast line of the body.\n' \
      >"$dir.home/message"
    GIT_AUTHOR_DATE="1767247200 +0000" GIT_COMMITTER_DATE="1767247200 +0000" git commit -q -F "$dir.home/message"
    git log -1 --format=%B | grep -q "$(printf 'override \342\200\256 stays')" \
      || die "fx-wip: HEAD's body does not hold U+202E"
    [ "$(git log -1 --format=%B | wc -l | tr -d ' ')" = 6 ] || die "fx-wip: HEAD's message is not 5 lines and a final newline"
    # Unstaged: an LF file and a CRLF file (the worktree keeps CRLF, the blob is LF), each with two changed lines apart
    # from each other, so staging exactly one of them shows.
    printf 'line 1\nline 2 changed\nline 3\nline 4\nline 5 changed\nline 6\n' >src/app.txt
    printf 'first\r\nsecond changed\r\nthird\r\nfourth changed\r\n' >crlf.txt
    # Staged: a modified file and a new one.
    printf 'Notes\n\n- one\n- two\n' >notes.txt
    printf 'A new staged file.\n' >staged-new.txt
    git add notes.txt staged-new.txt
    # Untracked: a file, a file with an extension to ignore, a file in a folder to ignore.
    mkdir -p logs
    printf 'Not tracked yet.\n' >untracked.txt
    printf 'temporary\n' >build.tmp
    printf 'debug output\n' >logs/debug.log
    [ "$(git cat-file -p HEAD:crlf.txt | od -An -c | tr -d ' \n')" = 'first\nsecond\nthird\nfourth\n' ] \
      || die "fx-wip: crlf.txt's blob is not LF"
    od -An -c crlf.txt | grep -q '\\r' || die "fx-wip: crlf.txt is not CRLF in the working tree"
    [ "$(git diff --numstat | tr '\t\n' ' ;')" = "2 2 crlf.txt;2 2 src/app.txt;" ] \
      || die "fx-wip: the unstaged files do not have two changed lines each"
    # As the app reads it: the repo's own config only (no environment overrides).
    local status
    status="$(env -u GIT_CONFIG_COUNT -u GIT_CONFIG_KEY_0 -u GIT_CONFIG_VALUE_0 -u GIT_CONFIG_KEY_1 -u GIT_CONFIG_VALUE_1 \
      -u GIT_CONFIG_KEY_2 -u GIT_CONFIG_VALUE_2 git status --porcelain --untracked-files=normal | tr '\n' ';')"
    [ "$status" = " M crlf.txt;M  notes.txt; M src/app.txt;A  staged-new.txt;?? build.tmp;?? logs/;?? untracked.txt;" ] \
      || die "fx-wip: unexpected status: $status"
  )
  rm -rf "$dir.home"
}

# limits_fixture <dir>: the blame notices' repo (see "fixtures"), hermetic and fixed like diff_fixture's (own HOME, no
# user or system config, a fixed identity and dates), with its identity in its own config as wip_fixture's.
limits_fixture() {
  local dir="$1"
  mkdir -p "$dir" "$dir.home"
  (
    cd "$dir"
    unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
      GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME
    export HOME="$dir.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
    export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
    export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
    export GIT_CONFIG_COUNT=3 \
      GIT_CONFIG_KEY_0=commit.gpgSign GIT_CONFIG_VALUE_0=false \
      GIT_CONFIG_KEY_1=core.autocrlf GIT_CONFIG_VALUE_1=false \
      GIT_CONFIG_KEY_2=gc.auto GIT_CONFIG_VALUE_2=0
    git init -q
    git symbolic-ref HEAD refs/heads/main
    git config user.name "Histq QA"
    git config user.email "qa@histq.invalid"
    printf 'The limits fixture: big.txt is over the 2 MiB cap, image.png is binary.\n' >readme.txt
    limit_files 1 "$dir"
    git add readme.txt big.txt image.png
    GIT_AUTHOR_DATE="1767250800 +0000" GIT_COMMITTER_DATE="1767250800 +0000" git commit -q -m "Add the limits fixture"
    limit_files 2 "$dir"
    [ "$(wc -c <big.txt | tr -d ' ')" = 2200000 ] || die "fx-limits: big.txt is not 2,200,000 bytes"
    [ "$(git cat-file -s HEAD:big.txt)" = 2200000 ] || die "fx-limits: HEAD's big.txt is not 2,200,000 bytes"
    # As the app reads it: the repo's own config only (no environment overrides).
    local status
    status="$(env -u GIT_CONFIG_COUNT -u GIT_CONFIG_KEY_0 -u GIT_CONFIG_VALUE_0 -u GIT_CONFIG_KEY_1 -u GIT_CONFIG_VALUE_1 \
      -u GIT_CONFIG_KEY_2 -u GIT_CONFIG_VALUE_2 git status --porcelain --untracked-files=normal | tr '\n' ';')"
    [ "$status" = " M image.png;" ] || die "fx-limits: unexpected status: $status"
  )
  rm -rf "$dir.home"
}

# endings_fixture <dir>: the editor gate's line endings repo (see "fixtures"), hermetic and fixed like diff_fixture's
# (own HOME, no user or system config, a fixed identity and dates), with its identity in its own config as wip_fixture's.
# Each ending file's bytes are written with printf and checked after.
endings_fixture() {
  local dir="$1"
  mkdir -p "$dir" "$dir.home"
  (
    cd "$dir"
    unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
      GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME
    export HOME="$dir.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
    export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
    export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
    export GIT_CONFIG_COUNT=3 \
      GIT_CONFIG_KEY_0=commit.gpgSign GIT_CONFIG_VALUE_0=false \
      GIT_CONFIG_KEY_1=core.autocrlf GIT_CONFIG_VALUE_1=false \
      GIT_CONFIG_KEY_2=gc.auto GIT_CONFIG_VALUE_2=0
    git init -q
    git symbolic-ref HEAD refs/heads/main
    git config user.name "Histq QA"
    git config user.email "qa@histq.invalid"
    printf '# Endings fixture\n\nThe untracked .txt files each have one kind of line break.\n' >README.md
    git add README.md
    GIT_AUTHOR_DATE="1767254400 +0000" GIT_COMMITTER_DATE="1767254400 +0000" git commit -q -m "Add the endings fixture"
    printf '\357\273\277first\r\nsecond\r\nthird' >crlf-bom.txt
    printf 'first\nsecond\nthird\n' >lf.txt
    printf 'first\r\nsecond\nthird\n' >mixed.txt
    printf 'first\rsecond\nthird\n' >lone-cr.txt
    printf 'first\342\200\250second\nthird\n' >ls.txt
    printf 'first\302\205second\nthird\n' >nel.txt
    printf 'first\013second\nthird\n' >vt.txt
    printf 'first\014second\nthird\n' >ff.txt
    # file:hex of its exact bytes ("first" 6669727374, "second" 7365636f6e64, "third" 7468697264).
    local check name hex
    for check in \
      crlf-bom.txt:efbbbf66697273740d0a7365636f6e640d0a7468697264 \
      lf.txt:66697273740a7365636f6e640a74686972640a \
      mixed.txt:66697273740d0a7365636f6e640a74686972640a \
      lone-cr.txt:66697273740d7365636f6e640a74686972640a \
      ls.txt:6669727374e280a87365636f6e640a74686972640a \
      nel.txt:6669727374c2857365636f6e640a74686972640a \
      vt.txt:66697273740b7365636f6e640a74686972640a \
      ff.txt:66697273740c7365636f6e640a74686972640a; do
      name="${check%%:*}"
      hex="$(od -An -v -tx1 "$name" | tr -d ' \n')"
      [ "$hex" = "${check#*:}" ] || die "fx-endings: $name has the bytes $hex, not ${check#*:}"
    done
    # As the app reads it: the repo's own config only (no environment overrides).
    local status
    status="$(env -u GIT_CONFIG_COUNT -u GIT_CONFIG_KEY_0 -u GIT_CONFIG_VALUE_0 -u GIT_CONFIG_KEY_1 -u GIT_CONFIG_VALUE_1 \
      -u GIT_CONFIG_KEY_2 -u GIT_CONFIG_VALUE_2 git status --porcelain --untracked-files=normal | tr '\n' ';')"
    [ "$status" = "?? crlf-bom.txt;?? ff.txt;?? lf.txt;?? lone-cr.txt;?? ls.txt;?? mixed.txt;?? nel.txt;?? vt.txt;" ] \
      || die "fx-endings: unexpected status: $status"
  )
  rm -rf "$dir.home"
}

# stash_fixture <dir>: the conflicting pop's repo (see "fixtures"), hermetic and fixed like wip_fixture's (own HOME, no
# user or system config, a fixed identity and dates), with its identity and core.autocrlf=false in its own config. The
# pop's conflict is checked in a copy, deleted after.
stash_fixture() {
  local dir="$1"
  mkdir -p "$dir" "$dir.home"
  (
    cd "$dir"
    unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
      GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME
    export HOME="$dir.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
    export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
    export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
    export GIT_CONFIG_COUNT=2 \
      GIT_CONFIG_KEY_0=commit.gpgSign GIT_CONFIG_VALUE_0=false \
      GIT_CONFIG_KEY_1=gc.auto GIT_CONFIG_VALUE_1=0
    git init -q
    git symbolic-ref HEAD refs/heads/main
    git config user.name "Histq QA"
    git config user.email "qa@histq.invalid"
    git config core.autocrlf false
    printf '# Stash fixture\n\nIts one stash conflicts on pop.\n' >README.md
    printf 'line 1\nline 2\nline 3\n' >file.txt
    git add README.md file.txt
    GIT_AUTHOR_DATE="1767258000 +0000" GIT_COMMITTER_DATE="1767258000 +0000" git commit -q -m "Add the stash fixture"
    printf 'line 1\nline 2 from the stash\nline 3\n' >file.txt
    GIT_AUTHOR_DATE="1767261600 +0000" GIT_COMMITTER_DATE="1767261600 +0000" git stash push -q -m "Change line 2"
    printf 'line 1\nline 2 from HEAD\nline 3\n' >file.txt
    GIT_AUTHOR_DATE="1767265200 +0000" GIT_COMMITTER_DATE="1767265200 +0000" git commit -q -am "Change line 2 differently"
    [ "$(git stash list --format=%s | tr '\n' ';')" = "On main: Change line 2;" ] || die "fx-stash: not one stash"
    [ -z "$(git status --porcelain --untracked-files=normal)" ] || die "fx-stash: the working tree is not clean"
    # The pop, in a copy: it stops on file.txt's conflict and keeps the stash.
    cp -R "$dir" "$dir.home/pop"
    cd "$dir.home/pop"
    if git stash pop -q >/dev/null 2>&1; then die "fx-stash: the pop did not stop on a conflict"; fi
    [ "$(git ls-files -u | cut -f2 | sort -u)" = file.txt ] || die "fx-stash: the pop left no conflict in file.txt"
    [ "$(git stash list | wc -l | tr -d ' ')" = 1 ] || die "fx-stash: the conflicting pop did not keep the stash"
  )
  rm -rf "$dir.home"
}

# ops_fixture <dir>: the local operations' repo (see "fixtures"), hermetic and fixed like stash_fixture's (own HOME, no
# user or system config, a fixed identity and dates), with its identity and core.autocrlf=false in its own config. Its
# origin is a bare repo in its own .git (so the zip carries it), reached by a relative URL. Each case is checked in its
# own copy of the finished fixture, deleted after.
ops_fixture() {
  local dir="$1"
  mkdir -p "$dir" "$dir.home"
  (
    cd "$dir"
    unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
      GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME
    export HOME="$dir.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
    export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
    export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
    export GIT_CONFIG_COUNT=2 \
      GIT_CONFIG_KEY_0=commit.gpgSign GIT_CONFIG_VALUE_0=false \
      GIT_CONFIG_KEY_1=gc.auto GIT_CONFIG_VALUE_1=0
    # Fixed, increasing dates: one hour per commit after the stash fixture's.
    local t=1767268800
    commit() {
      t=$((t + 3600))
      GIT_AUTHOR_DATE="$t +0000" GIT_COMMITTER_DATE="$t +0000" git commit -q "$@"
    }
    git init -q
    git symbolic-ref HEAD refs/heads/main
    git config user.name "Histq QA"
    git config user.email "qa@histq.invalid"
    git config core.autocrlf false
    printf '# Ops fixture\n\nBranches and tags for checkout, delete, fast-forward, merge, cherry-pick and revert.\n' >README.md
    printf 'line 1\nline 2\nline 3\nline 4\nline 5\nline 6\n' >app.txt
    printf 'conflict line\n' >conflict.txt
    printf 'pick line\n' >pick.txt
    printf 'revert line v1\n' >revert.txt
    git add README.md app.txt conflict.txt pick.txt revert.txt
    commit -m "Add the ops fixture"
    local base
    base="$(git rev-parse HEAD)"
    git branch ff-target
    # other: app.txt's line 2, 4 lines away from the worktree's change, so an auto-stash re-applies cleanly.
    git switch -q -c other
    printf 'line 1\nline 2 from other\nline 3\nline 4\nline 5\nline 6\n' >app.txt
    commit -am "Change line 2 of app.txt on other"
    git switch -q -c unmerged "$base"
    printf 'Not merged yet.\n' >unmerged.txt
    git add unmerged.txt
    commit -m "Add unmerged.txt"
    printf 'Not merged yet.\nStill not merged.\n' >unmerged.txt
    commit -am "Extend unmerged.txt"
    git switch -q -c conflict "$base"
    printf 'conflict line from conflict\n' >conflict.txt
    commit -am "Change conflict.txt on conflict"
    git switch -q --detach "$base"
    printf 'pick line from pick-stops\n' >pick.txt
    commit -am "Change pick.txt off main"
    git tag pick-stops
    # feature: 3 commits pushed, then the local branch moved back to the first and given 1 of its own.
    git switch -q -c feature "$base"
    printf 'feature 1\n' >feature.txt
    git add feature.txt
    commit -m "Start the feature"
    local feature1
    feature1="$(git rev-parse HEAD)"
    printf 'feature 1\nfeature 2\n' >feature.txt
    commit -am "Extend the feature on origin"
    printf 'feature 1\nfeature 2\nfeature 3\n' >feature.txt
    commit -am "Extend the feature on origin again"
    git init -q --bare .git/origin.git
    git --git-dir=.git/origin.git symbolic-ref HEAD refs/heads/main
    git remote add origin .git/origin.git
    git push -q -u origin feature
    git reset -q --hard "$feature1"
    # No ORIG_HEAD left from this reset: an abort must not find a stale one.
    git update-ref -d ORIG_HEAD
    printf 'feature 1\nfeature local\n' >feature.txt
    commit -am "Extend the feature locally"
    git branch --no-track feature-behind "$feature1"
    git branch -q -u origin/feature feature-behind
    git switch -q main
    printf 'conflict line from main\n' >conflict.txt
    commit -am "Change conflict.txt on main"
    printf 'pick line from main\n' >pick.txt
    commit -am "Change pick.txt on main"
    printf 'revert line v2\n' >revert.txt
    commit -am "Change revert.txt to v2"
    git tag revert-stops
    printf 'revert line v3\n' >revert.txt
    commit -am "Change revert.txt to v3"
    git push -q -u origin main
    printf 'line 1\nline 2\nline 3\nline 4\nline 5\nline 6 changed\n' >app.txt
    # As the app reads it: the repo's own config only (no environment overrides).
    local status
    status="$(env -u GIT_CONFIG_COUNT -u GIT_CONFIG_KEY_0 -u GIT_CONFIG_VALUE_0 -u GIT_CONFIG_KEY_1 -u GIT_CONFIG_VALUE_1 \
      git status --porcelain --untracked-files=normal | tr '\n' ';')"
    [ "$status" = " M app.txt;" ] || die "fx-ops: unexpected status: $status"
    [ "$(git symbolic-ref HEAD)" = refs/heads/main ] || die "fx-ops: HEAD is not main"
    [ "$(git config remote.origin.url)" = .git/origin.git ] || die "fx-ops: origin's URL is not .git/origin.git"
    [ "$(git rev-list --count ff-target..main)" = 4 ] && [ "$(git rev-list --count main..ff-target)" = 0 ] \
      || die "fx-ops: ff-target is not 4 behind main"
    [ "$(git rev-list --count main..unmerged)" = 2 ] || die "fx-ops: unmerged does not have 2 commits outside main"
    local pair
    for pair in main:origin/main feature:origin/feature feature-behind:origin/feature; do
      [ "$(git rev-parse --abbrev-ref "${pair%%:*}@{upstream}")" = "${pair#*:}" ] \
        || die "fx-ops: ${pair%%:*} does not track ${pair#*:}"
    done
    [ "$(git rev-list --left-right --count main...origin/main | tr '\t' ' ')" = "0 0" ] \
      || die "fx-ops: main is not even with origin/main"
    [ "$(git rev-list --left-right --count feature...origin/feature | tr '\t' ' ')" = "1 2" ] \
      || die "fx-ops: feature is not 1 ahead and 2 behind origin/feature"
    [ "$(git rev-list --left-right --count feature-behind...origin/feature | tr '\t' ' ')" = "0 2" ] \
      || die "fx-ops: feature-behind is not 2 behind origin/feature"
    # Each case in its own copy: a moved fixture still reaches its origin, from the top and from a subfolder.
    local copy="$dir.home/copy"
    ops_copy() { rm -rf "$copy"; cp -R "$dir" "$copy"; cd "$copy"; }
    ops_copy
    mkdir sub
    [ "$(git ls-remote origin refs/heads/feature | cut -f1)" = "$(git rev-parse origin/feature)" ] \
      && [ "$(git -C sub ls-remote origin refs/heads/feature | cut -f1)" = "$(git rev-parse origin/feature)" ] \
      || die "fx-ops: a copy does not reach its origin"
    git -C sub fetch -q origin || die "fx-ops: a copy cannot fetch from its origin"
    ops_copy
    if git checkout -q other >/dev/null 2>&1; then die "fx-ops: checking out other was not refused"; fi
    [ "$(git symbolic-ref HEAD)" = refs/heads/main ] || die "fx-ops: the refused checkout moved HEAD"
    git stash push -q && git checkout -q other && git stash pop -q >/dev/null \
      || die "fx-ops: the auto-stash checkout of other did not re-apply cleanly"
    [ "$(sed -n '2p;6p' app.txt | tr '\n' ';')" = "line 2 from other;line 6 changed;" ] \
      || die "fx-ops: app.txt does not hold both changes after the auto-stash checkout"
    ops_copy
    if git branch -q -d unmerged >/dev/null 2>&1; then die "fx-ops: deleting unmerged was not refused"; fi
    ops_copy
    git switch -q ff-target 2>/dev/null || die "fx-ops: checking out ff-target was refused"
    git merge -q --ff-only main || die "fx-ops: ff-target does not fast-forward to main"
    ops_copy
    if git merge -q --no-edit conflict >/dev/null 2>&1; then die "fx-ops: merging conflict did not stop"; fi
    [ -f .git/MERGE_HEAD ] && [ "$(git diff --name-only --diff-filter=U)" = conflict.txt ] \
      || die "fx-ops: merging conflict did not stop on conflict.txt"
    ops_copy
    if git cherry-pick pick-stops >/dev/null 2>&1; then die "fx-ops: cherry-picking pick-stops did not stop"; fi
    [ -f .git/CHERRY_PICK_HEAD ] && [ "$(git diff --name-only --diff-filter=U)" = pick.txt ] \
      || die "fx-ops: cherry-picking pick-stops did not stop on pick.txt"
    ops_copy
    if git revert --no-edit revert-stops >/dev/null 2>&1; then die "fx-ops: reverting revert-stops did not stop"; fi
    [ -f .git/REVERT_HEAD ] && [ "$(git diff --name-only --diff-filter=U)" = revert.txt ] \
      || die "fx-ops: reverting revert-stops did not stop on revert.txt"
  )
  rm -rf "$dir.home"
}

# limit_files <version> <dir>: version 1 writes the limits fixture's big.txt (2,200,000 bytes of 100-byte lines) and
# image.png (8 x 8 px, blue); version 2 only image.png again (orange), so the PNG differs.
limit_files() {
  python3 -I - "$1" "$2" <<'PY'
import os
import struct
import sys
import zlib

version, root = sys.argv[1], sys.argv[2]


def chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))


def png(rgb, size=8):
    rows = b"".join(b"\x00" + bytes(rgb) * size for _ in range(size))
    header = struct.pack(">IIBBBBB", size, size, 8, 2, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b"")


with open(os.path.join(root, "image.png"), "wb") as f:
    f.write(png((40, 110, 240) if version == "1" else (240, 150, 40)))
if version == "1":
    # 22,000 lines of 99 characters and a newline.
    with open(os.path.join(root, "big.txt"), "w", encoding="ascii", newline="\n") as f:
        for i in range(1, 22001):
            f.write(f"line {i:06d} ".ljust(99, "x") + "\n")
PY
}

# image_files <version> <dir>: writes version 1 or 2 of the fixture's images and binary file into <dir> (version 2
# also adds images/huge.png and images/photo.heic).
image_files() {
  python3 -I - "$1" "$2" <<'PY'
import base64
import os
import sys

version, root = sys.argv[1], sys.argv[2]
IMAGES = {
    "logo1.png": (
        "iVBORw0KGgoAAAANSUhEUgAAAHgAAABQCAYAAADSm7GJAAABPklEQVR42u3dsW3CUBSFYb8raBkkDRVNpmCeDJB52CFlqsxDAQtE"
        "ggJkv3O/v7aE3/l9rm1Z2MsCAAAAAAAAzMCYcaeP39fbs9v+fe0HwUFCCZ9I8CvFdhU9OkntKLu6y13zd9s0eEsBp7W5yM1ucwkz"
        "W3IJMVtyCS9bcgktW3IJK1tyCSl7/0s42euoBdGUoz57PSWM7HUZ0UY0CG72CG6m9e0c4//z8/H5eKPLaVXJh/PvWKXB6e01okEw"
        "CMYWBTv/ajAIBsEgGAQTDIJBMAgGwdiA4O7vxNBgEAyCsaZg52ENxuyCtViDQTA2LdiYbtBgko1ozC5Yixs0mOQGI5rkpcfbZmf6"
        "98PsB2UJLXvilPCyTyclxOxrhRJm9oXg8GKT7Cv80p7s2zffTXIf7MtnBPt2IQAAAAAAAN7NHRhriiDaSs2TAAAAAElFTkSuQmCC"
    ),
    "logo2.png": (
        "iVBORw0KGgoAAAANSUhEUgAAAHgAAABQCAYAAADSm7GJAAABKklEQVR42u3dsZWCQBSG0cEK7MZmCKjCIqzCgGbshg4wNTDwyAAz"
        "792bbLSLZ7/5OZDslgIAAAAAAAAkNWz55vH1WKP8IubbfTj6mss0rtfnvOt1L854bAKfZJnG9fOrwAjc23oFFlxgMQVOHV7gwOsV"
        "2FM0R653j4ULbMEITLVbb+3btMAWTG+vRgInOhQCB16vwAkOh8CB1yuwp2jOXG+NnyOwBSMwuz1cbf15Alswvb0aCZzo4AgceL0C"
        "JzhAAgder8Ceomlpvf9cS2ALRmC352avKbAF09urkcCJDpfAgdcrcIJDJnDg9QrsKZqW1/vL5xHYghHY7bnZzyWwBdPbq5HAiQ6g"
        "wIHXW8rGP+kvcFu+/XsACw68XoE9RVtv759ZYAAAAAD68AYkUoHT6XfITQAAAABJRU5ErkJggg=="
    ),
    "photo1.jpg": (
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAYEBQYFBAYGBQYHBwYIChAKCgkJChQODwwQFxQYGBcUFhYaHSUfGhsjHBYWICwgIyYn"
        "KSopGR8tMC0oMCUoKSj/2wBDAQcHBwoIChMKChMoGhYaKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgo"
        "KCgoKCgoKCj/wAARCABQAHgDASIAAhEBAxEB/8QAGwABAAMBAQEBAAAAAAAAAAAAAAUGBwgEAgP/xAA+EAABAwMBBAUHCAsAAAAA"
        "AAABAAIDBAURIQYSMUEHExY1USIyU5Ky0dIUQlRVYXOCoxckM1JxkZShpMHh/8QAGgEBAAIDAQAAAAAAAAAAAAAAAAUGAgMHBP/E"
        "ADgRAAEDAgIIAQcNAAAAAAAAAAEAAgMEEQUxBhIUYXGRsdFRByEjUlOB4RMVMjM0NUFCcnOisvD/2gAMAwEAAhEDEQA/AOo0RERE"
        "REREVR2n29tFildT5dWVYa7MdOWkMcNN17s+Sc501IxqOGc8ufShfarebRimomb+80xx7793XDSXZB5agDhy4KTpsIqqkazW2Hif"
        "N8V4Z8RghNibnctxRc/fpC2o+s/8eL4VZbN0sTici9UEToTwfSZDm6H5riQ7JxzGNeK9EuAVcYuLO4HuAtUeL07zY3HH4XWuIoyw"
        "Xy332ibU26dsg3QXxkjfiJzo5vI6H7DjTIUmoZ7HRuLXixCkWuDxrNNwiIixWSIiIiIiIiIiIiLM+knbv5F1tpskv63q2oqGH9l4"
        "taf3vE/N/j5tx2zvDbHs3W1nWdXNuGOAjBJkcMNwDocHUjwB0K5wmkkmlfLM90kr3FznuOS4nUknmVYcDw5s7jPKLgZDxKh8VrHR"
        "ARMzPRfKIiuSrSIiIikLFeKyx3KOtt8m5KzQg6te3m1w5g/9GCAV0DsntHR7S20VNIdyVmBNA45dE7/YPI8/sIIHOdLTy1U7YYG7"
        "8js4GQM4GeauvR8bns/tDDLO2WO3y5ZUtY5rgRg7pIzyJByNcZxxwa1pAaHV9NK1kgFwC4AkcDn+Nt/vU1hJqQ70bHOYTY2BIB/2"
        "e5bkiiO0dq+lflv9ydo7V9K/Lf7lR9upfat5jurTs03qHkVLoojtHavpX5b/AHL7hv8AbZpmRR1O897g1o6twyTw5IK6mJsJG8wh"
        "p5R+Q8ipRERepaURERFmPTlVyMt9qowG9VLK+VxI1BYABj7PLP8AZZCtb6c6eV1JaKlrcwxvkjc7I0c4NLRjjwY7+SyRX3A7bEy2"
        "/qVU8UvtLr7uiIiKWUciIiIpTZjvym/F7JV9VC2Y78pvxeyVfVxfyjfecf7Y/s5dF0R+xO/UejUREVBVpReuz97UX37PaC8i9dn7"
        "2ovv2e0Ftg+tbxHVYSfQPBagiIunKooiIiKudIFnF62WrIQ1zp4WmogDWlxL2g6AA6kjLefnZxoudl1Ysh6T9iZIJai92prpIXuM"
        "tVDxMZOpePFvMjlx4ebZcBxBsRNPIbA5cfD3qExakLx8swZZrMURFblXURERFKbMd+U34vZKvqoWy7JZL9SMp4JJ5XOLWxxgFxJa"
        "RzwMcyToACVr/ZGv9NS+s74VyLygUNRPiEb4mEjUA/k7ur/orURR0jmvdY6x6BV1FYuyNf6al9Z3wp2Rr/TUvrO+FUX5qrPZlWbb"
        "IPWCrq9dn72ovv2e0FL9ka/01L6zvhX70Gy9bT11PM+WmLY5GvIDnZwDnwWyHDKtsjSYzmFg+rhLSA4K5IiLoCrSIiIiIiIizvaf"
        "oxorhK6os0rbfKWuLoS0uje7iMa+QOWgIxjA01zy57DbRW/eL7bLPGH7gfTkS73HUNb5QGnEgLodFMU2OVMA1SdYb8+fe6jZ8Lgl"
        "Nx5ju7Lmjs3fPqa5f0r/AHKzWboxvdXORceqt8LeL3ObK46HzWtOOIGckcea3FF6JdIqhwsxoG/Nao8GhabuJKr2yeydu2bgHyVn"
        "WVjmBktS/wA5+udBwaM8h4DOSMqwoig5ZXzOL5DclSkcbY2hrBYIiItazREREREREX//2Q=="
    ),
    "photo2.jpg": (
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAYEBQYFBAYGBQYHBwYIChAKCgkJChQODwwQFxQYGBcUFhYaHSUfGhsjHBYWICwgIyYn"
        "KSopGR8tMC0oMCUoKSj/2wBDAQcHBwoIChMKChMoGhYaKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgo"
        "KCgoKCgoKCj/wAARCABQAHgDASIAAhEBAxEB/8QAGwABAAIDAQEAAAAAAAAAAAAAAAQFBgcIAwL/xAA5EAABAwMABQcLBAMBAAAA"
        "AAABAAIDBAURBhIVITEHExZVgrLRIjU2QVRhdJOUo9IyUXGBFCNykf/EABsBAQABBQEAAAAAAAAAAAAAAAADAQIEBQYH/8QALxEA"
        "AgEBBQYFAwUAAAAAAAAAAAECAwQREhQxBRMhMlFSQXGBkfAWM7EGocHR8f/aAAwDAQACEQMRAD8A6jRF8yPbHG58jmsY0FznOOAA"
        "PWSgPpFA2zbOsaL57fFNs2zrGi+e3xVL0R72HcieigbZtnWNF89vim2bZ1jRfPb4pehvYdyJ6KBtm2dY0Xz2+KbZtnWNF89vil6G"
        "9h3InovOCaKoibLBIyWN3B7HBwP9heiqSJ38UERfEsjIonySvayNgLnOccBoHEk/sg1PtERAEREAUC/+Yrj8NJ3Sp6gX/wAxXH4a"
        "TulUehZV5H5Gl0RFgnFBERAEREBtnQb0Wou333K+VDoN6LUXb77lfLNhyo7Gy/Zh5L8BYPyp3r/CtLbdA/FRV/rwd7Yhx4HIyd3D"
        "BGsFnC0JphdRedIaurjc4wZ1IckkajdwIzjAO92PeVBaqmCFy1Z0GxLJmLRikuEePr4f36G3dCLqLvo5SzFznTRDmJi4lxL2gbyT"
        "xJGHf2r5ar5IrlzVfV26R+GzMEsYc/A1m7iA31kg5/hn/m1FfQnjgmY21LNlrTKC01Xr8uCIimNeFAv/AJiuPw0ndKnqBf8AzFcf"
        "hpO6VR6FlXkfkaXREWCcUEREAREQG2dBvRai7ffcr5UOg3otRdvvuV8s2HKjsbL9mHkvwYnyl3U27Rx8MTmiasPMAZGQwjyjg8Rj"
        "yfdrBaXWS6f3rbN/k5p+tSU2YocHIOP1OG8jefWOIDVjS1VoqY58NEejbIsmWsyUlxfFku0Vz7bdKWtj1i6CRry1rtUuAO9uf2Iy"
        "P7XQ0UjJYmSRPa+N4DmuachwPAg/sublujk0upuOjjIZXNM1GeYIyMlgHknA4DHk+/VKmsc7m4mu/UVmxU4114cH6/P3MsREWxOR"
        "CgX/AMxXH4aTulT1Av8A5iuPw0ndKo9CyryPyNLoiLBOKCIiAIiIDbOg3otRdvvuX1pneNiWCepYcVD/APVB/wBnODwI3AE79xxj"
        "1r50G9FqLt99y15yp3Rtdf20sMmtDRs1DjBHOHe7BHZBzwLSp6tTd0r1qehbBsmalTjLRJN+38mGIiLUnpAWZ8ll0bQ391LNJqw1"
        "jNQZwBzg3tyT2gMcS4LDF6Us8lLUxVEDtWaJ4kY7AOHA5B3q+nPBJSILVQVooypPxX+HSCLwoallbQ09VEHCOeNsrQ7iA4ZGffvR"
        "btcTzVpxdzPdedRCyogkhmbrRyNLHDOMgjBC9EQo1fwZQ9EbJ7F91/5J0RsnsX3X/kr5Fbgj0IMrR7F7IoeiNk9i+6/8k6I2T2L7"
        "r/yV8iYI9BlaPYvZFD0RsnsX3X/knRGyexfdf+SvkTBHoMrR7F7Iqa0CxaPzbKpJJXQsPMwRtdIS4nduzkjJyd/DK0rLZL3LK+SW"
        "2XJ8jyXOc6neS4niSccV0Aiiq0FVuvehutnbSyEXGEE7/lxz7sC8dU3D6Z/gmwLx1TcPpn+C6CRQ5KPU2P1JV7Ec+7AvHVNw+mf4"
        "JsC8dU3D6Z/gugkTJR6j6kq9iMO5MTWw2WWiuFLVQOp5Mx89CWAsdvwM7yQ7WJ/kIsxRZcI4IqJorTW39WVW668//9k="
    ),
    "icon1.gif": (
        "R0lGODdheABQAIEAAP////KwNS+G+wAAACwAAAAAeABQAEAI/wABCBxIsKDBgwgTKlzIsKHDhxAjSpxIsaLFiQIyatzIsaPHjwIu"
        "ihxJEKTJkyhBklzJMKXLlx4DyJxJs6bNmzhrsgQAs2fPnECDBt3J06fRk0KTKpVJtOTRpxqXSgXaVCHUl1Wzat3KtavXr2ANXg1L"
        "duBVqGVXnl3bMa1EtmenyrW5E+7VuXiZNrVrNC/ernxT+p3r1izawogTK17MuLHjxy1NQk4bOORktZVVXo6Yuedmq52ffi4Y2uVg"
        "uURLmz4tta5qwayXun6NNLbS1LRN2r6NO3fM3UKr+v4NnKrW4VGLGwfse7TIys69noxOvbr169iza9/Ovbv3786NgoCvyHd85M7m"
        "xdJOX3Q4eOQcucP/mH2+5ur2JVPPPz08fwHKLYcZfwHmNBuBBd50YH4JKsjSfxk1SNeDEEqoE4X/WUjTgvZpOFNvDHoYAIgdirgX"
        "gh4KF2KKKs4n4ohZlcjicci9KB1y7OXGnlPo7XhQeT46JF6QRBZp5JFIJlldQAA7"
    ),
    "icon2.gif": (
        "R0lGODdheABQAIEAAP///1zJivBgXAAAACwAAAAAeABQAEAI/wABCBxIsKDBgwgTKlzIsKHDhxAjSpxIsaJFgQEyatzIsaPHjyA7"
        "XjQoYOTDkChTquRoUoDLly5NLlxJs6ZIijBz6pR50KbPmhJ1Ch3Kc+DPoykdDl3KtKRMpFA/KmxKlerIqFg3HqzKlWvRr2DDih1L"
        "tqzZs2glZl3LM+fZtVkvWh0LF+vErjDD1o0KEe/SonuhMvTr1WRgpAkJK07LWLFjt4wjS55MubLly5gza97MueLho0Vfov38U6ZQ"
        "s6R9jmRaNrVNi1XJugZ6F6/Y2TRr+9WLW2XExzEB906qFLhonsOJLzR+2nDykMuZE736HGRi6U0vVre+Ffvczqu9d74FX1E8YfLo"
        "06tfz769+/fw48ufT7++/fvCt99sm1a/x9DBoeYfS6YdJ+CAGhWY14EIBtBSc7I1mFF409EloYNy/RWhhBmyZiGH5cV224UhFgbW"
        "hRgGZRtvIP523okkurjYVyjKOGN+DfZlHI0xNoQdjggW9+NTPUY3pHMtTmUekUkiZJ6BFtWo5JMBelYkSVRCSZGU3WWppVpXDuTl"
        "TlY2KdCYZG4ZJpoQ4ncmm23eB6eGbtZp55145qmnfQEBADs="
    ),
    "badge1.webp": (
        "UklGRooAAABXRUJQVlA4TH0AAAAvd8ATEDU4DNi2bb7vPb3Sgya7B3ih1NcV9n8C+Gx7aTRIV0boanfd66y7bVXRUzUdVdVPdd1U"
        "2Uu1nVTdR/Vd9MTbrmc66KmPl54b56rurj67+jGJ5xf3F48zcnF/kYtc5EKoxawQdmUwLIJlCVxvw/gmzC8j4RJyDvGxEwA="
    ),
    "badge2.webp": (
        "UklGRnYAAABXRUJQVlA4TGoAAAAvd8ATEAqHbdtIUqvb7jb2Z+K5/wicC/5civ2fgP+n4tU7nrSUFrIyNCMyOOORlo2Ty+aI9MBA"
        "dMEwpOXIOeXYZDRDfdqhOmk5dSo5ORBdUZa+KEparjmDXDUH7VGNu934SmqRlosn8IoP"
    ),
    "huge.png": (
        "iVBORw0KGgoAAAANSUhEUgAAEAQAAAACCAAAAAD0NeZ0AAAAI0lEQVR42u3QAQEAAAgCoGq50xsiTGAzAAAAQINTAAAAAB0eZY4A"
        "hGG9y8gAAAAASUVORK5CYII="
    ),
}
os.makedirs(os.path.join(root, "images"), exist_ok=True)
os.makedirs(os.path.join(root, "data"), exist_ok=True)


def write(path, data):
    with open(os.path.join(root, path), "wb") as f:
        f.write(data)


for name, ext in (("logo", "png"), ("photo", "jpg"), ("icon", "gif"), ("badge", "webp")):
    write(f"images/{name}.{ext}", base64.b64decode("".join(IMAGES[f"{name}{version}.{ext}"])))
# A NUL in the first 8,000 bytes: git calls it binary.
blob = bytes(range(256)) * 4
write("data/blob.bin", blob if version == "1" else blob[::-1])
if version == "2":
    write("images/huge.png", base64.b64decode("".join(IMAGES["huge.png"])))
    # An HEIF file's ftyp box (major brand heic) and nothing an HEIC decoder could use.
    write("images/photo.heic", b"\x00\x00\x00\x18ftypheic\x00\x00\x00\x00mif1heic" + bytes(64))
PY
}

remote_ssh() {
  [ $# -eq 0 ] || usage
  cat <<'NOTE'
remote-ssh: fetch steps over the VM's sshd (PowerShell in the VM; <user> is the VM user, e.g. thi; admin steps by
vmpal_exec_admin). Facts from phase 1 Results: sshd listens on 127.0.0.1 and ::1 only, DefaultShell is Git's bash, the
user is an administrator, so its key goes in C:\ProgramData\ssh\administrators_authorized_keys; host name localhost.

1. (admin) Start-Service sshd
2. A fresh bare remote from the fx-ops fixture's origin (refs main, feature), with a remote-only tag and one branch
   deleted there:
     Remove-Item -Recurse -Force C:\HistqQA\remote.git -ErrorAction SilentlyContinue
     git clone --bare C:\HistqQA\fx-src\ops\.git\origin.git C:\HistqQA\remote.git
     git -C C:\HistqQA\remote.git tag qa-remote-only main
     git -C C:\HistqQA\remote.git branch -D feature
3. A fresh fx-ops copy (unzipped from fx-ops.zip; never the fixture source itself) whose origin is that remote:
     git -C <copy> remote set-url origin ssh://<user>@localhost/C:/HistqQA/remote.git
4. The key: a -HistqSshProbe <name> run's %USERPROFILE%\.ssh\histq-qa-<name>; (admin) its .pub line appended to
   administrators_authorized_keys (ACL SYSTEM and Administrators only); that probe's scanned localhost lines
   (<its state dir>\known_hosts) appended to the real %USERPROFILE%\.ssh\known_hosts (the op-run uses the real one).
5. Confirm before the app runs (lists HEAD, main and qa-remote-only, no feature):
     git -C <copy> -c core.sshCommand="C:/Windows/System32/OpenSSH/ssh.exe -o BatchMode=yes -o IdentitiesOnly=yes -i C:/Users/<user>/.ssh/histq-qa-<name>" ls-remote origin
   If it fails, stop and fix the setup (the URL form thi@localhost:C:/HistqQA/remote.git also worked in phase 1).
6. Run the app on the copy with
     -HistqSshKey C:\Users\<user>\.ssh\histq-qa-<name> -HistqOpRun "remote-tags origin;fetch-tag origin qa-remote-only;fetch-all prune;bg-fetch"
   (fetch-tag first: a plain fetch follows the remote's tags), then on the Mac:
     qa-data.sh check-fetch op-run.json --pruned feature --tag qa-remote-only
7. The proxy case: a second fresh copy set up as in 3, plus
     git -C <copy2> config http.proxy http://127.0.0.1:9
   run with -HistqSshKey ... -HistqOpRun "bg-fetch", then
     qa-data.sh check-fetch op-run.json --expect-error bg-fetch=BackgroundFetchError
8. Clean up: ssh-keygen -R localhost (real known_hosts), remove the key pair and its authorized_keys line, delete the
   copies and C:\HistqQA\remote.git, check no git.exe is left, (admin) Stop-Service sshd.
NOTE
}

check_fetch() {
  [ $# -ge 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$@" <<'PY'
import json
import sys

FETCH_KINDS = ("fetch-all", "fetch", "fetch-tag", "remote-tags", "bg-fetch")
path = sys.argv[1]
options = sys.argv[2:]
remote = "origin"
pruned = None
tag = None
expected = {}
i = 0
while i < len(options):
    if options[i] not in ("--remote", "--pruned", "--tag", "--expect-error") or i + 1 >= len(options):
        print(f"check-fetch: bad argument {options[i]!r}", file=sys.stderr)
        sys.exit(2)
    flag, value = options[i], options[i + 1]
    i += 2
    if flag == "--remote":
        remote = value
    elif flag == "--pruned":
        pruned = value
    elif flag == "--tag":
        tag = value
    else:
        step, sep, kind = value.partition("=")
        if not sep or not step or not kind:
            print(f"check-fetch: --expect-error needs <step>=<Type>, not {value!r}", file=sys.stderr)
            sys.exit(2)
        expected[step] = kind

with open(path, encoding="utf-8-sig") as f:
    probe = json.load(f)
steps = probe.get("steps") if isinstance(probe.get("steps"), list) else []
failed = False
checked = 0


def grade(ok, label, value):
    global failed, checked
    print(f"{'PASS' if ok else 'FAIL'}  {label}: {json.dumps(value)}")
    failed |= not ok
    checked += 1


def words(step):
    return (step.get("step") or "").split()


def refs(step, field):
    return {entry.get("ref"): entry.get("object") for entry in step.get(field) or [] if isinstance(entry, dict)}


def tags_of(step, name):
    for entry in step.get("tags") or []:
        if isinstance(entry, dict) and entry.get("remote") == name:
            return entry.get("tags") or []
    return None


def error_types(step):
    types = set()
    for error in step.get("errors") or []:
        if isinstance(error, dict):
            types.update(value for value in (error.get("type"), error.get("cause")) if value)
    return types


print(f"INFO  spec: {probe.get('spec')}")
if probe.get("error"):
    grade(False, "run error", probe.get("error"))
for step in steps:
    w = words(step)
    kind = w[0] if w else ""
    listed = tags_of(step, remote)
    print(f"INFO  [{step.get('index')}] {step.get('step')}: {step.get('result')}"
          + (f"  {remote} tags: {len(listed)}" if listed is not None else "")
          + (f"  message: {step.get('message')}" if step.get("message") else ""))
    for error in step.get("errors") or []:
        print(f"INFO      error: {json.dumps(error)}")
    if kind in expected:
        grade(step.get("result") == "false" and expected[kind] in error_types(step),
              f"'{step.get('step')}' failed with {expected[kind]}",
              {"result": step.get("result"), "errors": sorted(error_types(step))})
        grade("refsBefore" in step and refs(step, "refsBefore") == refs(step, "refsAfter"),
              f"'{step.get('step')}' left the refs unchanged",
              {"before": len(refs(step, "refsBefore")), "after": len(refs(step, "refsAfter"))})
    else:
        grade(step.get("result") == "ok", f"'{step.get('step')}' ok",
              {"result": step.get("result"), "errors": sorted(error_types(step))})

if pruned is not None:
    name = f"refs/remotes/{remote}/{pruned}"
    runs = [step for step in steps if words(step) == ["fetch-all", "prune"]]
    if not runs:
        grade(False, "a 'fetch-all prune' step", None)
    for step in runs:
        before, after = refs(step, "refsBefore"), refs(step, "refsAfter")
        grade(name in before and name not in after, f"'{step.get('step')}' pruned {name}",
              {"before": name in before, "after": name in after})

if tag is not None:
    name = f"refs/tags/{tag}"
    runs = [step for step in steps if words(step) == ["fetch-tag", remote, tag]]
    if not runs:
        grade(False, f"a 'fetch-tag {remote} {tag}' step", None)
    for step in runs:
        before, after = refs(step, "refsBefore"), refs(step, "refsAfter")
        grade(name not in before and name in after, f"'{step.get('step')}' created {name}",
              {"before": name in before, "after": after.get(name)})

for step in steps:
    w = words(step)
    if w and w[0] == "bg-fetch" and "bg-fetch" not in expected:
        listed = tags_of(step, remote)
        grade(bool(listed), f"'{step.get('step')}' returned {remote}'s tags",
              None if listed is None else [entry.get("name") for entry in listed])
        if tag is not None and listed is not None:
            print(f"INFO  {tag} in {remote}'s bg-fetch tags: {any(entry.get('name') == tag for entry in listed)}")

for kind in expected:
    if not any(words(step)[:1] == [kind] for step in steps):
        grade(False, f"a '{kind}' step (expected to fail)", None)
if not any(words(step)[:1] and words(step)[0] in FETCH_KINDS for step in steps):
    grade(False, "a fetch step", [step.get("step") for step in steps])
if checked == 0:
    print("FAIL  nothing checked")
    failed = True
print("check-fetch: FAIL" if failed else "check-fetch: PASS")
sys.exit(1 if failed else 0)
PY
}

check_autofetch() {
  [ $# -ge 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$@" <<'PY'
import json
import sys

OFFERED = (3, 5, 10, 30)
path = sys.argv[1]
options = sys.argv[2:]
pulled = []
pruned = []
rescheduled = []
stopped = False
i = 0


def bad(message):
    print(f"check-autofetch: {message}", file=sys.stderr)
    sys.exit(2)


def full_ref(name):
    return name if name.startswith("refs/") else f"refs/remotes/{name}"


while i < len(options):
    flag = options[i]
    if flag == "--stopped":
        stopped = True
        i += 1
    elif flag == "--pulled" and i + 2 < len(options):
        ref, wanted = options[i + 1], options[i + 2].lower()
        if len(wanted) < 7 or any(c not in "0123456789abcdef" for c in wanted):
            bad(f"--pulled needs a hash of 7+ hex characters, not {options[i + 2]!r}")
        pulled.append((full_ref(ref), wanted))
        i += 3
    elif flag == "--pruned" and i + 1 < len(options):
        pruned.append(full_ref(options[i + 1]))
        i += 2
    elif flag == "--rescheduled" and i + 1 < len(options):
        try:
            rescheduled.append(int(options[i + 1]))
        except ValueError:
            bad(f"--rescheduled needs a number, not {options[i + 1]!r}")
        i += 2
    else:
        bad(f"bad argument {flag!r}")

failed = False
checked = 0


def grade(ok, label, value):
    global failed, checked
    print(f"{'PASS' if ok else 'FAIL'}  {label}: {json.dumps(value)}")
    failed |= not ok
    checked += 1


try:
    with open(path, encoding="utf-8-sig") as f:
        loaded = json.load(f)
except (OSError, ValueError) as error:
    loaded = None
    grade(False, "autofetch.json is a JSON list", str(error))
events = [e for e in loaded if isinstance(e, dict)] if isinstance(loaded, list) else []
if loaded is not None and not isinstance(loaded, list):
    grade(False, "autofetch.json is a JSON list", type(loaded).__name__)


def time_of(event):
    value = event.get("time")
    return value if isinstance(value, str) else ""


def refs(event, field):
    return {entry.get("ref"): (entry.get("object") or "").lower()
            for entry in event.get(field) or [] if isinstance(entry, dict)}


schedules = [e for e in events if e.get("event") == "schedule"]
ticks = [e for e in events if e.get("event") == "tick"]
ran = [e for e in ticks if e.get("result") == "ran"]

for e in events:
    if e.get("event") == "schedule":
        print(f"INFO  {time_of(e)} [{e.get('folder')}] schedule pref={e.get('prefValue')} {e.get('state')}"
              f" period={e.get('effectivePeriodSeconds')}s override={e.get('overrideSeconds')}")
    elif e.get("result") == "skipped":
        print(f"INFO  {time_of(e)} [{e.get('folder')}] tick skipped: {e.get('reason')}")
    else:
        before, after = refs(e, "refsBefore"), refs(e, "refsAfter")
        changed = sorted(r for r in set(before) | set(after) if before.get(r) != after.get(r))
        print(f"INFO  {time_of(e)} [{e.get('folder')}] tick {e.get('result')}: refs {len(before)} -> {len(after)},"
              f" changed {changed}" + (f", errorKind {e.get('errorKind')}" if e.get("errorKind") else "")
              + (f", refsError {e.get('refsError')}" if e.get("refsError") else ""))

for e in ran:
    grade(not e.get("errorKind") and not e.get("refsError") and "refsBefore" in e and "refsAfter" in e,
          f"tick at {time_of(e)} [{e.get('folder')}] ran clean",
          {"errorKind": e.get("errorKind"), "refsError": e.get("refsError")})

for ref, wanted in pulled:
    hits = [e for e in ran
            if refs(e, "refsAfter").get(ref, "").startswith(wanted)
            and not refs(e, "refsBefore").get(ref, "").startswith(wanted)]
    grade(bool(hits), f"a tick brought {ref} to {wanted}",
          [time_of(e) for e in hits] or [refs(e, "refsAfter").get(ref) for e in ran])

for ref in pruned:
    hits = [e for e in ran if ref in refs(e, "refsBefore") and ref not in refs(e, "refsAfter")]
    grade(bool(hits), f"a tick pruned {ref}", [time_of(e) for e in hits])

for value in rescheduled:
    hits = []
    for n, e in enumerate(schedules):
        if (e.get("state") == "started" and e.get("prefValue") == value
                and any(s.get("folder") == e.get("folder") for s in schedules[:n])):
            hits.append(e)
    grade(bool(hits), f"a reschedule started at pref {value}",
          [{"time": time_of(e), "folder": e.get("folder")} for e in hits])
    for e in hits:
        override = e.get("overrideSeconds")
        expected = override if override is not None else value * 60
        grade(value in OFFERED and e.get("effectivePeriodSeconds") == expected,
              f"its period at {time_of(e)} is {expected}s", e.get("effectivePeriodSeconds"))

if stopped:
    hits = []
    for folder in sorted({str(e.get("folder")) for e in schedules}):
        mine = [e for e in schedules if str(e.get("folder")) == folder]
        last = mine[-1]
        later = [t for t in ticks if str(t.get("folder")) == folder and time_of(t) > time_of(last)]
        print(f"INFO  [{folder}] last schedule: {last.get('state')} at {time_of(last)}, ticks after it: {len(later)}")
        if last.get("state") == "stopped" and not later:
            hits.append(folder)
    grade(bool(hits), "a tab stopped with no tick after", hits)

if checked == 0:
    print("FAIL  nothing checked")
    failed = True
print("check-autofetch: FAIL" if failed else "check-autofetch: PASS")
sys.exit(1 if failed else 0)
PY
}

check_hints() {
  [ $# -ge 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$@" <<'PY'
import json
import sys

CHANGED = "HostKeyChanged"
path = sys.argv[1]
options = sys.argv[2:]
expected = []
i = 0


def bad(message):
    print(f"check-hints: {message}", file=sys.stderr)
    sys.exit(2)


while i < len(options):
    if options[i] != "--expect" or i + 1 >= len(options):
        bad(f"bad argument {options[i]!r}")
    value = options[i + 1]
    i += 2
    step, sep, rest = value.partition("=")
    kind, comma, flag = rest.partition(",")
    if not sep or not step.strip() or not kind or (comma and flag != "trust"):
        bad(f"--expect needs <step>=<kind>[,trust], not {value!r}")
    if comma and kind == CHANGED:
        bad(f"--expect {value!r}: a changed key never offers Trust Host")
    expected.append((step.strip(), kind, bool(comma)))

try:
    with open(path, encoding="utf-8-sig") as f:
        probe = json.load(f)
except (OSError, ValueError) as error:
    probe = str(error)
if not isinstance(probe, dict):
    print(f"FAIL  {path} is a JSON object: {json.dumps(probe if isinstance(probe, str) else type(probe).__name__)}")
    print("check-hints: FAIL")
    sys.exit(1)
steps = [step for step in probe.get("steps") or [] if isinstance(step, dict)]
failed = False
checked = 0


def grade(ok, label, value):
    global failed, checked
    print(f"{'PASS' if ok else 'FAIL'}  {label}: {json.dumps(value)}")
    failed |= not ok
    checked += 1


def text(step):
    return (step.get("step") or "").strip()


def kinds(step):
    return [kind for kind in step.get("failureKinds") or [] if isinstance(kind, str)]


def matches(step, name):
    words = text(step).split()
    return text(step) == name or (bool(words) and words[0] == name)


print(f"INFO  spec: {probe.get('spec')}")
if probe.get("error"):
    grade(False, "run error", probe.get("error"))
for step in steps:
    print(f"INFO  [{step.get('index')}] {step.get('step')}: {step.get('result')}"
          + (f"  kinds: {kinds(step)}" if step.get("failureKinds") is not None else "")
          + (f"  trustOffered: {step.get('trustOffered')}" if step.get("trustOffered") is not None else "")
          + (f"  trustHost: {step.get('trustHost')}" if step.get("trustHost") else ""))
    if step.get("hint"):
        print(f"INFO      hint: {step.get('hint')}")

for name, kind, trust in expected:
    hits = [step for step in steps if matches(step, name)]
    if not hits:
        grade(False, f"a '{name}' step (expected to fail with {kind})", [text(step) for step in steps])
    for step in hits:
        label = f"[{step.get('index')}] '{text(step)}'"
        grade(step.get("result") == "false" and kind in kinds(step), f"{label} failed with {kind}",
              {"result": step.get("result"), "kinds": kinds(step)})
        hint = step.get("hint")
        if text(step).split()[0] != "bg-fetch" and kind not in ("Other", "BackgroundFetchError"):
            grade(isinstance(hint, str) and hint.strip() != "", f"{label} has a hint", hint)
        grade(step.get("trustOffered") is trust, f"{label} {'offers' if trust else 'does not offer'} Trust Host",
              step.get("trustOffered"))

for step in steps:
    if CHANGED in kinds(step):
        grade(step.get("trustOffered") is not True, f"[{step.get('index')}] '{text(step)}' (changed key) offers no trust",
              step.get("trustOffered"))

if checked == 0:
    print("FAIL  nothing checked")
    failed = True
print("check-hints: FAIL" if failed else "check-hints: PASS")
sys.exit(1 if failed else 0)
PY
}

check_trust() {
  [ $# -ge 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$@" <<'PY'
import json
import sys

path = sys.argv[1]
options = sys.argv[2:]
refused = None


def bad(message):
    print(f"check-trust: {message}", file=sys.stderr)
    sys.exit(2)


if options == ["--trusted"] or not options:
    refused = None
elif len(options) == 2 and options[0] == "--refused" and options[1]:
    refused = options[1]
else:
    bad(f"bad arguments {options!r}: give --trusted or --refused <kind>")

try:
    with open(path, encoding="utf-8-sig") as f:
        probe = json.load(f)
except (OSError, ValueError) as error:
    probe = str(error)
if not isinstance(probe, dict):
    print(f"FAIL  {path} is a JSON object: {json.dumps(probe if isinstance(probe, str) else type(probe).__name__)}")
    print("check-trust: FAIL")
    sys.exit(1)
failed = False
checked = 0


def grade(ok, label, value):
    global failed, checked
    print(f"{'PASS' if ok else 'FAIL'}  {label}: {json.dumps(value)}")
    failed |= not ok
    checked += 1


keys = [key for key in probe.get("keys") or [] if isinstance(key, dict)]
print(f"INFO  host: {probe.get('host')}  knownHostsName: {probe.get('knownHostsName')}")
for key in keys:
    print(f"INFO  key: {key.get('type')} {key.get('fingerprint')}")
if probe.get("error"):
    print(f"INFO  error: {probe.get('error')}  (step {probe.get('failedStep')})")


def fingerprinted():
    return bool(keys) and all(key.get("type") and str(key.get("fingerprint") or "").startswith("SHA256:")
                              for key in keys)


if refused is None:
    grade(probe.get("ok") is True and probe.get("trusted") is True, "trusted",
          {"ok": probe.get("ok"), "trusted": probe.get("trusted")})
    grade(not probe.get("errorKind"), "no errorKind", probe.get("errorKind"))
    grade(fingerprinted(), "scanned keys with SHA256 fingerprints", len(keys))
else:
    grade(probe.get("trusted") is not True and probe.get("ok") is not True, "not trusted",
          {"ok": probe.get("ok"), "trusted": probe.get("trusted")})
    grade(probe.get("errorKind") == refused, f"refused with {refused}", probe.get("errorKind"))
    if probe.get("failedStep") == "trust" or refused == "KeyChanged":
        grade(probe.get("knownHostsUnchanged") is True, "known_hosts unchanged", probe.get("knownHostsUnchanged"))
    if refused == "KeyChanged":
        grade(probe.get("failedStep") == "trust", "refused at the trust step", probe.get("failedStep"))
        grade(fingerprinted(), "the scanned keys kept, with SHA256 fingerprints", len(keys))

if checked == 0:
    print("FAIL  nothing checked")
    failed = True
print("check-trust: FAIL" if failed else "check-trust: PASS")
sys.exit(1 if failed else 0)
PY
}

check_push() {
  [ $# -eq 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$1" <<'PY'
import json
import re
import sys

path = sys.argv[1]
try:
    with open(path, encoding="utf-8-sig") as f:
        raw = f.read()
    probe = json.loads(raw)
except (OSError, ValueError) as error:
    raw, probe = "", str(error)
failed = False
checked = 0


def v(value):
    """A VM value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def grade(ok, label, value):
    global failed, checked
    print(f"{'PASS' if ok else 'FAIL'}  {label}: {v(json.dumps(value))}")
    failed |= not ok
    checked += 1


if not isinstance(probe, dict):
    print(f"FAIL  {v(path)} is a JSON object: {v(json.dumps(probe if isinstance(probe, str) else type(probe).__name__))}")
    print("check-push: FAIL")
    sys.exit(1)

SHA = re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$")


def sha(field):
    value = probe.get(field)
    return value if isinstance(value, str) and SHA.match(value) else None


print(f"INFO  name: {v(probe.get('name'))}  profileSshKey: {v(probe.get('profileSshKey'))}")
if probe.get("error") or probe.get("failedStep"):
    print(f"INFO  error: {v(probe.get('error'))}  (step {v(probe.get('failedStep'))}, kind {v(probe.get('errorKind'))})")

grade(probe.get("ok") is True and not probe.get("error"), "ok, no error", {"ok": probe.get("ok")})
grade(probe.get("profileFound") is True and probe.get("originMatches") is True,
      "the profile found and origin's push URL the given one",
      {"profileFound": probe.get("profileFound"), "originMatches": probe.get("originMatches")})
grade(probe.get("credentialPresent") is True, "the seeded canary credential present", probe.get("credentialPresent"))
grade(probe.get("decision") == "OtherUrl", "the gate withheld the token from the ssh push (OtherUrl)",
      probe.get("decision"))
grade(probe.get("controlDecision") == "Attach" and probe.get("controlHoldsCanary") is True,
      "control: the canary attaches for https://localhost",
      {"controlDecision": probe.get("controlDecision"), "controlHoldsCanary": probe.get("controlHoldsCanary")})
before, pushed, after = sha("remoteBefore"), sha("pushedSha"), sha("remoteAfterPush")
grade(probe.get("pushed") is True and None not in (before, pushed, after) and after == pushed and pushed != before,
      "pushed: the remote ref moved to the new commit",
      {"remoteBefore": probe.get("remoteBefore"), "pushedSha": probe.get("pushedSha"),
       "remoteAfterPush": probe.get("remoteAfterPush")})
grade(probe.get("hookRan") is True and probe.get("hookEnvDumped") is True, "the pre-push hook ran and dumped its env",
      {"hookRan": probe.get("hookRan"), "hookEnvDumped": probe.get("hookEnvDumped")})
count = probe.get("hookHistqVarCount")
grade(probe.get("hookSawCanary") is False and isinstance(count, int) and not isinstance(count, bool) and count == 0,
      "the hook saw no canary and no HISTQ_GIT_*",
      {"hookSawCanary": probe.get("hookSawCanary"), "hookHistqVarCount": count})
lease, rewritten, after_lease = sha("leaseSha"), sha("rewrittenSha"), sha("remoteAfterLease")
grade(probe.get("leaseRefused") is True and probe.get("leaseErrorKind") == "NonFastForward"
      and None not in (lease, rewritten, after_lease, before, pushed)
      and lease == before and rewritten not in (pushed, before) and after_lease == pushed,
      "the stale lease refused as NonFastForward, the remote ref unchanged",
      {"leaseErrorKind": probe.get("leaseErrorKind"), "leaseSha": probe.get("leaseSha"),
       "rewrittenSha": probe.get("rewrittenSha"), "remoteAfterLease": probe.get("remoteAfterLease")})
grade(probe.get("credentialGone") is True and probe.get("cleanupWin32Error") is None,
      "the credential deleted afterwards",
      {"credentialGone": probe.get("credentialGone"), "cleanupWin32Error": probe.get("cleanupWin32Error")})
grade("histq-qa-canary" not in raw, "no canary text in the file", {"canaryTextFound": "histq-qa-canary" in raw})

if checked == 0:
    print("FAIL  nothing checked")
    failed = True
print("check-push: FAIL" if failed else "check-push: PASS")
sys.exit(1 if failed else 0)
PY
}

check_toasts() {
  [ $# -eq 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$1" <<'PY'
import json
import re
import sys

path = sys.argv[1]
try:
    with open(path, encoding="utf-8-sig") as f:
        raw = f.read()
    probe = json.loads(raw)
except (OSError, ValueError) as error:
    raw, probe = "", str(error)
failed = False
checked = 0


def v(value):
    """A VM value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def grade(ok, label, value):
    global failed, checked
    print(f"{'PASS' if ok else 'FAIL'}  {label}: {v(json.dumps(value))}")
    failed |= not ok
    checked += 1


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def within(value, low, high):
    return number(value) and low <= value <= high


if not isinstance(probe, dict):
    print(f"FAIL  {v(path)} is a JSON object: {v(json.dumps(probe if isinstance(probe, str) else type(probe).__name__))}")
    print("check-toasts: FAIL")
    sys.exit(1)

print(f"INFO  name: {v(probe.get('name'))}")
if probe.get("error"):
    print(f"INFO  error: {v(probe.get('error'))}")
grade(probe.get("ok") is True and not probe.get("error"), "ok, no error", {"ok": probe.get("ok")})

# The footer's running status: the title in the click's turn and first frame, the ring only after SpinnerDelay.
runs = probe.get("running")
runs = [run for run in runs if isinstance(run, dict)] if isinstance(runs, list) else []
grade(len(runs) == 3, "running-status runs recorded (3)", len(runs))
for i, run in enumerate(runs, 1):
    delay = run.get("spinnerDelayMs")
    spinner = run.get("spinnerMs")
    print(f"INFO  running {i}: titleFrame {v(run.get('titleFrame'))} ({v(run.get('titleMs'))} ms), spinnerMs {v(spinner)}"
          f" (frame {v(run.get('spinnerFrame'))}, delay {v(delay)}), endMs {v(run.get('endMs'))}")
    grade(run.get("done") is True and run.get("titleAtClick") is True and run.get("titleFrame") == 1,
          f"running {i}: the title shown in the click's frame",
          {"done": run.get("done"), "titleAtClick": run.get("titleAtClick"), "titleFrame": run.get("titleFrame")})
    grade(run.get("spinnerAtClick") is False and within(delay, 150, 150) and within(spinner, 150, 700),
          f"running {i}: the spinner shown only after 150 ms (and before the operation ended)",
          {"spinnerAtClick": run.get("spinnerAtClick"), "spinnerDelayMs": delay, "spinnerMs": spinner})
    grade(run.get("hiddenAfter") is True, f"running {i}: the status hidden once it ended", run.get("hiddenAfter"))

# The levels: each toast's kind, title, card and timing; "errors" hides the success card only.
TIMED = {"success": (2700, 4500), "failure": (5700, 7500), "warning": (5700, 7500)}
levels = probe.get("levels")
levels = {level.get("level"): level for level in levels if isinstance(level, dict)} if isinstance(levels, list) else {}
for name in ("all", "errors"):
    level = levels.get(name)
    if level is None:
        grade(False, f"{name}: level recorded", None)
        continue
    grade(level.get("levelApplied") is True, f"{name}: the toasts followed the level", level.get("levelApplied"))
    grade(level.get("held") is False, f"{name}: the pointer never held the timers", level.get("held"))
    toasts = level.get("toasts")
    toasts = [toast for toast in toasts if isinstance(toast, dict)] if isinstance(toasts, list) else []
    for role in ("success", "failure", "warning", "action"):
        found = [toast for toast in toasts if toast.get("role") == role]
        if len(found) != 1:
            grade(False, f"{name} {role}: recorded once", len(found))
            continue
        t = found[0]
        operation = t.get("operation")
        print(f"INFO  {name} {role}: kind {v(t.get('kind'))}, title {v(t.get('title'))}, shown {v(t.get('shown'))},"
              f" durationMs {v(t.get('durationMs'))}, shownForMs {v(t.get('shownForMs'))}")
        kind = "Failure" if role == "failure" else "Warning" if role == "warning" else "Success"
        title = f"{operation} failed" if role == "failure" else operation
        named = '"<operation> failed"' if role == "failure" else "its operation"
        grade(t.get("raised") is True and isinstance(operation, str) and operation != "" and t.get("kind") == kind
              and t.get("title") == title,
              f"{name} {role}: raised as {kind}, titled {named}",
              {"raised": t.get("raised"), "kind": t.get("kind"), "title": t.get("title"), "operation": operation})
        hidden = name == "errors" and role == "success"
        if hidden:
            grade(t.get("shown") is False, f"{name} {role}: no card (hidden by the level)", t.get("shown"))
            continue
        grade(t.get("shown") is True and t.get("look") == kind, f"{name} {role}: its card shown, drawn as {kind}",
              {"shown": t.get("shown"), "look": t.get("look")})
        if role == "action":
            grade(t.get("hasAction") is True and t.get("stillShown") is True and t.get("autoDismiss") is False
                  and within(t.get("shownForMs"), 6500, 60000),
                  f"{name} {role}: its button shown and no timer (still up after 6.5 s)",
                  {"hasAction": t.get("hasAction"), "stillShown": t.get("stillShown"),
                   "autoDismiss": t.get("autoDismiss"), "shownForMs": t.get("shownForMs")})
            continue
        low, high = TIMED[role]
        grade(t.get("hasAction") is False and t.get("autoDismiss") is True and within(t.get("durationMs"), low, high),
              f"{name} {role}: closed by itself after {low / 1000:g}-{high / 1000:g} s",
              {"autoDismiss": t.get("autoDismiss"), "durationMs": t.get("durationMs")})
        if role == "success":
            grade(t.get("hasCopy") is False, f"{name} {role}: no Copy button", t.get("hasCopy"))
        elif role == "warning":
            grade(t.get("hasDetail") is True and t.get("hasCopy") is False, f"{name} {role}: its detail, no Copy button",
                  {"hasDetail": t.get("hasDetail"), "hasCopy": t.get("hasCopy")})
        else:
            grade(t.get("hasDetail") is True and t.get("hasCopy") is True, f"{name} {role}: its hint and a Copy button",
                  {"hasDetail": t.get("hasDetail"), "hasCopy": t.get("hasCopy")})
            grade(t.get("copyHasTitle") is True and t.get("copyHasHost") is True and t.get("copyHasUserinfo") is False,
                  f"{name} {role}: the Copy text redacted (no userinfo, the host kept)",
                  {"copyHasTitle": t.get("copyHasTitle"), "copyHasHost": t.get("copyHasHost"),
                   "copyHasUserinfo": t.get("copyHasUserinfo")})

# A closed tab's cards close with its layout.
close = probe.get("close") if isinstance(probe.get("close"), dict) else {}
before, after = close.get("ownedBefore"), close.get("ownedAfter")
grade(number(before) and before >= 1 and after == 0 and not isinstance(after, bool) and close.get("layoutClosed") is True
      and close.get("tabGone") is True,
      "the closed tab's cards gone with its layout",
      {"ownedBefore": before, "ownedAfter": after, "layoutClosed": close.get("layoutClosed"),
       "tabGone": close.get("tabGone"), "closeMs": close.get("closeMs")})

grade("secret" not in raw, "no seeded password text in the file", {"seededTextFound": "secret" in raw})

if checked == 0:
    print("FAIL  nothing checked")
    failed = True
print("check-toasts: FAIL" if failed else "check-toasts: PASS")
sys.exit(1 if failed else 0)
PY
}

check_oprun() {
  [ $# -eq 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$1" <<'PY'
import json
import sys

with open(sys.argv[1], encoding="utf-8-sig") as f:
    probe = json.load(f)
steps = probe.get("steps") or []
failed = False
if probe.get("error"):
    print(f"FAIL  run: {probe.get('error')}")
    failed = True


def kind(step):
    return (step.get("step") or "").split(" ", 1)[0]


def refs(state, prefixes):
    return {r.get("ref"): r.get("object") for r in state.get("refs") or [] if (r.get("ref") or "").startswith(prefixes)}


def upstreams(state):
    return {r.get("ref"): r.get("upstream") for r in state.get("refs") or []
            if (r.get("ref") or "").startswith("refs/heads/")}


def differences(want, got, stash_ref):
    """What differs between two states: HEAD and its branch, the index tree, the operation in progress, the worktree
    hashes, refs/heads and refs/tags exactly, the branches' upstreams, the stash list as a set, and refs/stash with
    stash_ref."""
    out = []
    for name in ("head", "headRef", "indexTree", "operation"):
        if want.get(name) != got.get(name):
            out.append(f"{name} {want.get(name)} != {got.get(name)}")
    for state in (want, got):
        if state.get("indexTree") is None:
            out.append(f"no index tree ({state.get('indexError')})")
    files = [{f.get("path"): f.get("hash") for f in s.get("worktree") or []} for s in (want, got)]
    changed = sorted(p for p in files[0].keys() | files[1].keys() if files[0].get(p) != files[1].get(p))
    if changed:
        out.append("worktree " + ", ".join(f"{p} {files[0].get(p)} != {files[1].get(p)}" for p in changed[:5])
                   + (f" (+{len(changed) - 5})" if len(changed) > 5 else ""))
    named = [refs(s, ("refs/heads/", "refs/tags/")) for s in (want, got)]
    moved = sorted(r for r in named[0].keys() | named[1].keys() if named[0].get(r) != named[1].get(r))
    if moved:
        out.append("refs " + ", ".join(f"{r} {named[0].get(r)} != {named[1].get(r)}" for r in moved))
    tracked = [upstreams(s) for s in (want, got)]
    retracked = sorted(r for r in tracked[0].keys() & tracked[1].keys() if tracked[0].get(r) != tracked[1].get(r))
    if retracked:
        out.append("upstreams " + ", ".join(f"{r} {tracked[0].get(r)} != {tracked[1].get(r)}" for r in retracked))
    if stash_ref:
        stash = [refs(s, ("refs/stash",)).get("refs/stash") for s in (want, got)]
        if stash[0] != stash[1]:
            out.append(f"refs/stash {stash[0]} != {stash[1]}")
    lists = [set(s.get("stashes") or []) for s in (want, got)]
    if lists[0] != lists[1]:
        out.append(f"stashes {sorted(lists[0])} != {sorted(lists[1])}")
    return out


# Not journaled: never in an undo group (an undo after them undoes the op before).
NOT_JOURNALED = ("ff", "abort", "resolve")
# May stop on conflicts, leaving the operation in progress.
STOPPING = ("merge", "rebase", "pick", "revert", "continue", "skip")
checked = 0
before = None
# The state before an op that stopped: the continue or skip that completes it is undone back to it, an abort
# restores it.
stopped = None
abort_check = None
i = 0
while i < len(steps):
    step = steps[i]
    op = kind(step)
    label = f"step {step.get('index')} '{step.get('step')}'"
    if op == "state":
        if abort_check is not None:
            problems = differences(stopped.get("state") or {}, step.get("state") or {}, True)
            print(f"{'FAIL' if problems else 'PASS'}  {abort_check}: back to the state before the stop"
                  + (": " + "; ".join(problems) if problems else ""))
            failed = failed or bool(problems)
            checked += 1
            abort_check, stopped = None, None
        before = step
        i += 1
        continue
    group = steps[i:i + 6]
    if op in ("undo", "redo") or op in NOT_JOURNALED or [kind(s) for s in group] != [op, "state", "undo", "state", "redo", "state"]:
        nxt = steps[i + 1] if i + 1 < len(steps) and kind(steps[i + 1]) == "state" else None
        after = (nxt or {}).get("state") or {}
        why = step.get("toast") or step.get("message") or ""
        why = f" ({why})" if why else ""
        # A banner step needs a stop before it: without one it ran on nothing (an op that was refused, not stopped).
        if op in ("continue", "abort", "skip") and stopped is None:
            print(f"FAIL  {label}: no stopped op before it{why}")
            failed = True
            i += 1
            continue
        # A refusal changes nothing (an index with conflicts during a stop stays as it was).
        refused = nxt is not None and op not in ("undo", "redo", "resolve") and step.get("result") == "false" \
            and before is not None and not [d for d in differences(before.get("state") or {}, after, True)
                                            if not d.startswith("no index tree")]
        if refused:
            print(f"PASS  {label}: refused, nothing changed{why}")
            checked += 1
        elif nxt is not None and op in STOPPING and after.get("operation") and step.get("result") in ("ok", "false"):
            print(f"STOP  {label}: {after.get('operation')} in progress, conflicted {after.get('conflicted') or []}{why}")
            if stopped is None:
                stopped = before
        elif nxt is not None and op == "abort" and step.get("result") == "ok" and stopped is not None:
            abort_check = label
        elif op == "resolve" and step.get("result") == "ok" and stopped is not None:
            print(f"INFO  {label}: resolved (not journaled)")
        elif nxt is not None and op == "ff" and step.get("result") == "ok":
            print(f"INFO  {label}: done (not journaled, no undo pair)")
        else:
            print(f"FAIL  {label}: not followed by state;undo;state;redo;state" + (
                " (not journaled: check it outside a group)" if op in NOT_JOURNALED else "") + why)
            failed = True
        i += 1
        continue
    i += 6
    checked += 1
    problems = []
    # A continue or skip that completes a stopped op is undone back to the state before that op.
    if op in ("continue", "skip") and stopped is not None:
        before, stopped = stopped, None
    if before is None:
        problems.append("no state step before it")
    for s in group[0::2]:
        if s.get("result") != "ok":
            why = s.get("toast") or s.get("message") or ""
            problems.append(f"'{s.get('step')}' result {s.get('result')}" + (f" ({why})" if why else ""))
    if not problems:
        was, done, undone, redone = before.get("state") or {}, group[1].get("state") or {}, group[3].get("state") or {}, \
            group[5].get("state") or {}
        # refs/stash is compared unless the stash taken was not the newest (undoing a drop or a pop stores it on top).
        stash = step.get("stash")
        stash_ref = stash is None or (was.get("stashes") or [None])[0] == stash
        if not differences(was, done, stash_ref):
            problems.append("the op changed nothing")
        problems += [f"after undo: {d}" for d in differences(was, undone, stash_ref)]
        problems += [f"after redo: {d}" for d in differences(done, redone, stash_ref)]
    before = group[5]
    print(f"{'FAIL' if problems else 'PASS'}  {label}" + (": " + "; ".join(problems) if problems else ""))
    failed = failed or bool(problems)

if stopped is not None:
    print("FAIL  a stopped op was neither continued, skipped nor aborted in a checked group")
    failed = True
if checked == 0:
    print("FAIL  no <op>;state;undo;state;redo;state group, abort or refusal to check")
    failed = True
sys.exit(1 if failed else 0)
PY
}

check_rows() {
  [ $# -eq 2 ] || usage
  local fixture="$1" rows="$2"
  [ -d "$fixture" ] || die "no such folder: $fixture"
  [ -f "$rows" ] || die "no such file: $rows"
  qa_tmp="$(mktemp -d "${TMPDIR:-/tmp}/histq-qa-rows.XXXXXX")"
  # LogReader's arguments (date order, the app's default) with full ref names in %D, without the user's or the
  # system's git config (as the read environment).
  env GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 git -C "$fixture" log \
    --exclude=refs/stash '--exclude=refs/notes/*' '--exclude=refs/prefetch/*' '--exclude=refs/remotes/*/HEAD' --all \
    --date-order --decorate=full '--format=%H%x1f%P%x1f%D' >"$qa_tmp/log"
  python3 -I - "$rows" "$qa_tmp/log" <<'PY'
import json
import re
import sys

rows_path, log_path = sys.argv[1], sys.argv[2]
with open(rows_path, encoding="utf-8-sig") as f:
    probe = json.load(f)
if probe.get("error"):
    print(f"FAIL  rows.json error: {probe['error']}")
    sys.exit(1)
rows = probe.get("rows")
if not isinstance(rows, list) or not rows:
    print("FAIL  rows.json has no rows")
    sys.exit(1)

# Refs the app never lists: symbolic remote HEADs and what the log excludes.
EXCLUDED = re.compile(r"^refs/(stash$|notes/|prefetch/|remotes/[^/]+/HEAD$)")


def refs_of(decoration):
    refs = set()
    for part in filter(None, (p.strip() for p in decoration.split(","))):
        if part.startswith("HEAD -> "):
            part = part[len("HEAD -> "):]
        elif part.startswith("tag: "):
            part = part[len("tag: "):]
        if not EXCLUDED.match(part):
            refs.add(part)
    return refs


expected = []
with open(log_path, encoding="utf-8") as f:
    for line in f:
        line = line.rstrip("\n")
        if not line:
            continue
        sha, parents, decoration = (line.split("\x1f") + ["", ""])[:3]
        expected.append({"hash": sha, "parents": parents.split() if parents else [], "refs": refs_of(decoration)})
        if len(expected) == len(rows):
            break

differences = []
if len(expected) < len(rows):
    differences.append(f"git log has {len(expected)} commits, rows.json {len(rows)}")
for index, (want, got) in enumerate(zip(expected, rows)):
    if got.get("hash") != want["hash"]:
        differences.append(f"row {index}: hash {got.get('hash')} != {want['hash']}")
    if list(got.get("parents") or []) != want["parents"]:
        differences.append(f"row {index}: parents {got.get('parents')} != {want['parents']}")
    if set(got.get("refs") or []) != want["refs"]:
        differences.append(f"row {index}: refs {sorted(got.get('refs') or [])} != {sorted(want['refs'])}")

if differences:
    for difference in differences:
        print(f"DIFF  {difference}")
    print(f"FAIL  {len(differences)} differences in the first {len(rows)} rows")
    sys.exit(1)
print(f"MATCH  the first {len(rows)} rows (hash, parents, refs)")
PY
}

check() {
  [ $# -ge 1 ] && [ $# -le 2 ] || usage
  local file="$1" n="${2:-1000000}"
  [ -f "$file" ] || die "no such file: $file"
  is_count "$n" || die "[n] must be a positive number"
  check_probe spike "$file" "$n"
}

check_scroll() {
  [ $# -eq 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  check_probe scroll "$1" 0
}

# check_probe spike|scroll <file> <n>: spike.json (every gate check) or scroll.json (the scroll probe's only).
check_probe() {
  python3 -I - "$@" <<'PY'
import json
import sys

mode, path, expected = sys.argv[1], sys.argv[2], int(sys.argv[3])
with open(path, encoding="utf-8") as f:
    probe = json.load(f)

failed = False


def check(name, ok, value):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {name}: {json.dumps(value)}")
    failed = failed or not ok


def number(key):
    value = probe.get(key)
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) else None


def at_most(key, limit):
    value = number(key)
    check(f"{key} <= {limit}", value is not None and value <= limit, probe.get(key))


if probe.get("error"):
    check("error", False, probe["error"])

parsed = number("parsedCommits")
if mode == "spike":
    check(f"parsedCommits == {expected}", parsed == expected, probe.get("parsedCommits"))
    at_most("firstRowsMs", 1500)
    at_most("fullLoadMs", 15000)

if probe.get("probes") == "skipped":
    print('SKIP  all probe checks: "probes": "skipped" (an interactive -HistqScrollProbe 0 run)')
    sys.exit(1 if failed else 0)

# Run conditions: the probe ran the way the gate assumes.
frames = number("frameCount")
draws = number("drawCount")
check(
    "drawCount >= 0.9 * frameCount",
    frames is not None and draws is not None and draws >= 0.9 * frames,
    {"drawCount": probe.get("drawCount"), "frameCount": probe.get("frameCount")},
)
check("wheelStepsSent == 200", number("wheelStepsSent") == 200, probe.get("wheelStepsSent"))
seconds = number("scrollSeconds")
check("scrollSeconds >= 10", seconds is not None and seconds >= 10, probe.get("scrollSeconds"))

at_most("frameIntervalMedianMs", 17.5)
at_most("frameIntervalP95Ms", 33.4)
at_most("frameIntervalMaxMs", 100)
at_most("drawMsP95", 8)

if mode == "scroll":
    rows = "diff rows" if path.endswith("diffscroll.json") else "graph rows"
    print(f"INFO  parsedCommits ({rows}): {json.dumps(probe.get('parsedCommits'))}")
    for key in ("scrollPacing", "pacingDrawSteps", "pacingTimerSteps", "intervalsOver33", "intervalsOver100", "topIntervalsMs"):
        print(f"INFO  {key}: {json.dumps(probe[key]) if key in probe else '(absent)'}")
    sys.exit(1 if failed else 0)

last = number("lastRowIndex")
check("lastRowIndex == parsedCommits - 1", parsed is not None and last == parsed - 1, probe.get("lastRowIndex"))
check("lastRowFullyDrawn", probe.get("lastRowFullyDrawn") is True, probe.get("lastRowFullyDrawn"))
hit = number("lastRowHitTest")
check("lastRowHitTest == lastRowIndex", last is not None and hit == last, probe.get("lastRowHitTest"))

matches = probe.get("hitTestMatches")
if isinstance(matches, list):
    ok = len(matches) == 5 and all(m is True for m in matches)
else:
    ok = isinstance(matches, int) and not isinstance(matches, bool) and matches == 5
check("hitTestMatches (5 of 5)", ok, matches)
at_most("rowTopErrorPx", 0.5)
at_most("clickToHighlightFrames", 1)

backdrop = probe.get("backdrop")
mica = probe.get("micaSupported")
check(
    "backdrop != none, or micaSupported == false",
    backdrop in ("mica", "acrylic") or (backdrop == "none" and mica is False),
    {"backdrop": backdrop, "micaSupported": mica},
)

# Diagnostics, printed as they are (absent in an older spike.json).
for key in (
    "scrollPacing",
    "gcLatencyMode",
    "gcConcurrent",
    "gcServer",
    "pacingDrawSteps",
    "pacingTimerSteps",
    "firstTickAtMs",
    "secondTickAtMs",
    "firstIntervalMs",
    "firstIntervalIncludesSetup",
    "maxIntervalIndex",
    "maxIntervalAtMs",
    "topIntervalsMs",
    "intervalsOver33",
    "intervalsOver100",
    "drawIntervalMedianMs",
    "drawIntervalP95Ms",
    "drawIntervalMaxMs",
    "gcCount0Before",
    "gcCount0After",
    "gcCount1Before",
    "gcCount1After",
    "gcCount2Before",
    "gcCount2After",
    "gcPauseTotalMsBeforeProbe",
    "gcPauseMs",
    "gcTotalAllocatedBytesProbe",
    "subjectText",
    "probeDelaySeconds",
    "gcLatencyModeDuringProbe",
    "gcEventsDropped",
    "gcEventsError",
    "bisect",
    "layoutUpdatedCount",
    "sheetUpdateCount",
    "transformToVisualCount",
    "automationEventsCount",
    "automationRowPeersCreated",
):
    print(f"INFO  {key}: {json.dumps(probe[key]) if key in probe else '(absent)'}")

# GC.GetGCMemoryInfo per kind before and after the probe, one compact line each.
for key in ("gcInfoBefore", "gcInfoAfter"):
    info = probe.get(key)
    if not isinstance(info, dict):
        print(f"INFO  {key}: (absent)")
        continue
    for kind, value in info.items():
        print(f"INFO  {key}.{kind}: {json.dumps(value, separators=(',', ':'))}")

# The runtime's GC events (all of them are in spike.json), compactly: ms since the probe start, then GCStart (count,
# depth, reason, type), GCEnd (count, depth), and each pause from a GCSuspendEEBegin to the next GCRestartEEEnd.
events = probe.get("gcEvents")
if not isinstance(events, list):
    print("INFO  gcEvents: (absent)")
else:
    events = [e for e in events if isinstance(e, dict)]
    shown = []
    suspended = None
    for event in events:
        at = event.get("atMs")
        at = at if isinstance(at, (int, float)) and not isinstance(at, bool) else None
        event_id = event.get("id")
        if event_id == 1:
            # The number is the runtime's; the name only a reading of it.
            reason = "/".join(str(v) for v in (event.get("reason"), event.get("reasonName")) if v is not None)
            kind = "/".join(str(v) for v in (event.get("type"), event.get("typeName")) if v is not None)
            shown.append((at, f"GCStart count={event.get('count')} depth={event.get('depth')} reason={reason} type={kind}"))
        elif event_id == 2:
            shown.append((at, f"GCEnd   count={event.get('count')} depth={event.get('depth')}"))
        elif event_id == 9:
            suspended = at
        elif event_id == 3:
            pause = f"{at - suspended:.1f} ms" if at is not None and suspended is not None else "?"
            shown.append((suspended, f"pause   {pause}"))
            suspended = None
    print(f"INFO  gcEvents: {len(events)} events, {len(shown)} shown")
    # A pause is shown at its start, so it sorts before the GCStart it holds.
    for at, text in sorted(shown, key=lambda item: float("inf") if item[0] is None else item[0]):
        print(f"INFO    {at:9.1f} ms  {text}" if at is not None else f"INFO    {'?':>9} ms  {text}")

sys.exit(1 if failed else 0)
PY
}

# The M4 exit run's probe runs, one per line, fields split at "|": the result's name (<results-dir>/<name>.json), the
# fixture (fx-<fixture>.zip, its folder <fixture>), the probe's file in <stateDir>\Probes, the check, a prep step (- for
# none) and the probe's flags as flag|value pairs (the first value is the spec its JSON must record). Checks: tool:<ms>
# (check-tool), reflog, author, focus, recolour:<ms> (the median keyToColoursMs, as the phase 6 gate), save:<hex> (the
# saved file's exact bytes: crlf-bom.txt's with "Q" at the start of line 2, BOM, CRLF and no final newline kept) and
# oprun (check-oprun). The op runs are the phase 10, 12 and 13 runs that passed, minus "checkout other stash" (phase 12)
# and "rebase other;state;rebase other stash" (phase 13), whose undo is refused as on the Mac.
exit_m4_runs() {
  cat <<'RUNS'
tool-history|big-1m|tool-walk.json|tool:160|-|-HistqToolWalk|history:src/f1.txt,3
tool-blame|deep-file|tool-walk.json|tool:100|-|-HistqToolWalk|blame:src/Engine.swift,3
tool-reflog|graph|tool-walk.json|reflog|-|-HistqToolWalk|reflog
author-filter|graph|author-filter.json|author|other-author|-HistqAuthorFilter|other@histq.invalid|-HistqLoadProbe|YES
focus-line|graph|focus-line.json|focus|-|-HistqFocusLine|HEAD|-HistqLoadProbe|YES
editor-recolour|big-file|editor-run.json|recolour:350|-|-HistqEditorRun|Sources/Big.swift:insert@10:x;insert@12:y;insert@31075:x;insert@31077:y;insert@31079:z;state
editor-save-endings|endings|editor-run.json|save:efbbbf66697273740d0a517365636f6e640d0a7468697264|-|-HistqEditorRun|crlf-bom.txt:insert@2:Q;save;state
op-run-wip|wip|op-run.json|oprun|-|-HistqOpRun|state;commit;state;undo;state;redo;state;stage src/app.txt;state;undo;state;redo;state;unstage src/app.txt;state;undo;state;redo;state;stage src/app.txt;state;undo;state;redo;state;amend;state;undo;state;redo;state;edit-message;state;undo;state;redo;state;discard crlf.txt;state;undo;state;redo;state
op-run-stash|wip|op-run.json|oprun|-|-HistqOpRun|state;stash-save;state;undo;state;redo;state;stash-pop;state;undo;state;redo;state;stash-save;state;undo;state;redo;state;stash-apply;state;undo;state;redo;state;stash-drop;state;undo;state;redo;state
op-run-checkout|ops|op-run.json|oprun|-|-HistqOpRun|state;checkout revert-stops;state;undo;state;redo;state;checkout ff-target carry;state;undo;state;redo;state
op-run-checkout-tracking|ops|op-run.json|oprun|-|-HistqOpRun|state;checkout origin/feature as feature-2;state;undo;state;redo;state
op-run-checkout-stash|ops|op-run.json|oprun|-|-HistqOpRun|state;checkout conflict stash;state;undo;state;redo;state
op-run-branch-tag|ops|op-run.json|oprun|-|-HistqOpRun|state;branch-create qa-new;state;undo;state;redo;state;branch-create qa-co HEAD checkout;state;undo;state;redo;state;branch-rename ff-target ff-renamed;state;undo;state;redo;state;branch-delete unmerged force;state;undo;state;redo;state;tag-create qa-annotated HEAD QA annotated tag;state;undo;state;redo;state;tag-delete pick-stops;state;undo;state;redo;state
op-run-reset|ops|op-run.json|oprun|-|-HistqOpRun|state;reset soft HEAD~1;state;undo;state;redo;state;reset mixed HEAD~1;state;undo;state;redo;state;reset hard HEAD~1;state;undo;state;redo;state
op-run-merge-continue|ops|op-run.json|oprun|-|-HistqOpRun|state;merge conflict;state;continue;state;resolve conflict.txt theirs;continue;state;undo;state;redo;state
op-run-merge-abort|ops|op-run.json|oprun|-|-HistqOpRun|state;merge conflict;state;abort;state
op-run-merge-revert|ops|op-run.json|oprun|-|-HistqOpRun|state;merge unmerged no-ff;state;undo;state;redo;state;revert HEAD 1;state;undo;state;redo;state
op-run-merge-ff-only|ops|op-run.json|oprun|-|-HistqOpRun|state;checkout ff-target;state;undo;state;redo;state;merge main ff-only;state;undo;state;redo;state
op-run-ff|ops|op-run.json|oprun|-|-HistqOpRun|state;ff feature origin/feature;state;ff ff-target main;state;checkout feature;state;undo;state;redo;state;merge origin/feature ff-only;state
op-run-pick-continue|ops|op-run.json|oprun|-|-HistqOpRun|state;pick pick-stops;state;resolve pick.txt theirs;continue;state;undo;state;redo;state
op-run-revert-continue|ops|op-run.json|oprun|-|-HistqOpRun|state;revert revert-stops;state;resolve revert.txt theirs;continue;state;undo;state;redo;state
op-run-pick-revert|ops|op-run.json|oprun|-|-HistqOpRun|state;pick unmerged~1;state;undo;state;redo;state;revert HEAD;state;undo;state;redo;state
op-run-rebase-stash|ops|op-run.json|oprun|-|-HistqOpRun|state;rebase unmerged stash;state;undo;state;redo;state
op-run-rebase-skip|ops|op-run.json|oprun|-|-HistqOpRun|state;discard app.txt;state;undo;state;redo;state;rebase conflict;state;skip;state;undo;state;redo;state
op-run-rebase-continue|ops|op-run.json|oprun|-|-HistqOpRun|state;discard app.txt;state;undo;state;redo;state;rebase conflict;state;resolve conflict.txt theirs;continue;state;undo;state;redo;state
RUNS
}

# The checks exit-m4 does not do: the interactive and VM-side items of the exit list.
exit_m4_manual() {
  echo "Not checked here (interactive, in the VM): (4) footer and author picker (search, dim, Filter by This Author), line"
  echo "  focus (hover 150 ms, click, Esc, reload keeps it), Shift-range, Copy File Name; (5) History, Blame and Reflog from"
  echo "  their menus, and no git process left after closing a streaming history on big-1m; (6) no crash.log in any"
  echo "  state folder (each run's crash line above)."
}

exit_m4_plan() {
  [ $# -le 1 ] || usage
  local dir="${1:-$HOME/Downloads/HistqQA-probes/m4-exit}" count index=0
  local name fixture probe check prep rest state root args flags flag value
  count="$(exit_m4_runs | grep -c .)"
  echo "M4 exit run: $count probe runs in Windows VM 2 on the phase 14 CI build (README.md, VM chain), then:"
  echo "  windows/scripts/qa-data.sh exit-m4 $dir"
  echo "Fixtures (on the Mac): windows/scripts/qa-data.sh fixtures ~/Downloads/HistqQA-data graph wip endings ops and"
  echo "  windows/scripts/qa-data.sh perf-fixtures ~/Downloads/HistqQA-data; copy fx-graph, fx-wip, fx-endings, fx-ops,"
  echo "  fx-big-1m, fx-deep-file and fx-big-file .zip to 'Windows VM 2:C:\\HistqQA\\data'."
  echo "Each run: its \"ps\" line is one PowerShell argument, given as is (no Mac shell quoting) to Windows VM 2's"
  echo "  vmpal_exec: command powershell.exe, args -NoProfile -ExecutionPolicy Bypass -Command <ps>, timeoutSeconds 1800;"
  echo "  replace <RUN> with the CI run id (the build unzipped in Downloads\\Histq-win-<RUN>\\<RUN>, with"
  echo "  vm-install.ps1 beside its app folder, as the VM chain copies it). It unzips a fresh fixture"
  echo "  and empties the run's state folder first. Then its \"fetch\" line, then its \"crash\" line (expect no output)."
  # A fresh folder each round: a run that writes no probe file must be missing, never graded from an older round.
  echo "  First: rm -rf '$dir' && mkdir -p '$dir/incoming'"
  while IFS='|' read -r name fixture probe check prep rest <&3; do
    [ -n "$name" ] || continue
    index=$((index + 1))
    state="C:\\HistqQA\\state\\m4-exit-$name"
    root="C:\\HistqQA\\exit\\$name"
    # vm-install joins -AppArgs with spaces: every probe value is quoted for Histq.exe's own command line.
    args="'-HistqStateDir','$state','-HistqOpen','$root\\$fixture'"
    flags="$rest"
    while [ -n "$flags" ]; do
      flag="${flags%%|*}"
      flags="${flags#*|}"
      value="${flags%%|*}"
      if [ "$value" = "$flags" ]; then flags=""; else flags="${flags#*|}"; fi
      args="$args,'$flag','\"$value\"'"
    done
    echo
    echo "[$index/$count] $name  (fx-$fixture.zip, check $check)"
    printf '  ps:    Remove-Item -Recurse -Force %s, %s -ErrorAction SilentlyContinue; ' "$root" "$state"
    printf 'Expand-Archive -Force C:\\HistqQA\\data\\fx-%s.zip %s; ' "$fixture" "$root"
    if [ "$prep" = other-author ]; then
      # The phase 2 author check's repo: the graph fixture plus one commit by another author.
      printf "& 'C:\\\\Program Files\\\\Git\\\\cmd\\\\git.exe' -C %s\\\\%s -c user.name=Other -c user.email=other@histq.invalid " \
        "$root" "$fixture"
      printf 'commit --allow-empty -q -m Other-author; '
    fi
    printf '$f="$env:USERPROFILE\\Downloads\\Histq-win-<RUN>\\<RUN>"; & $f\\vm-install.ps1 -Folder $f -Wait -AppArgs %s\n' \
      "$args"
    printf "  fetch: rm -f '%s/%s.json' '%s/incoming/%s' && \"\$VMPAL\" --cli cp 'Windows VM 2:%s\\\\Probes\\\\%s' '%s/incoming/' && mv '%s/incoming/%s' '%s/%s.json'\n" \
      "$dir" "$name" "$dir" "$probe" "$state" "$probe" "$dir" "$dir" "$probe" "$dir" "$name"
    printf '  crash: "$VMPAL" --cli exec "Windows VM 2" --timeout 1m -- powershell.exe -NoProfile -Command '
    printf '"Get-Content %s\\Logs\\crash.log -ErrorAction SilentlyContinue"\n' "$state"
  done 3< <(exit_m4_runs)
  echo
  echo "Journal kinds (UndoJournal.Kind) and the op runs that undo and redo them:"
  echo "  commit, amend (amend, edit-message), stage, unstage: op-run-wip; discard: op-run-wip, op-run-rebase-skip,"
  echo "    op-run-rebase-continue"
  echo "  stashSave, stashPop, stashApply, stashDrop: op-run-stash"
  echo "  checkout: op-run-checkout, op-run-checkout-tracking, op-run-checkout-stash, op-run-merge-ff-only, op-run-ff"
  echo "  createBranch, renameBranch, deleteBranch, createTag, deleteTag: op-run-branch-tag; reset: op-run-reset"
  echo "  merge: op-run-merge-continue, op-run-merge-revert, op-run-merge-ff-only (op-run-merge-abort: abort restores)"
  echo "  rebase: op-run-rebase-stash, op-run-rebase-skip, op-run-rebase-continue"
  echo "  cherryPick: op-run-pick-continue, op-run-pick-revert; revert: op-run-revert-continue, op-run-merge-revert,"
  echo "    op-run-pick-revert"
  echo "  not run: am (patch files and git am are M6), resolve (its undo is ResolveNotSupported until the conflict editor)"
  echo "Left out (undo refused as on the Mac): \"checkout other stash\" (phase 12), \"rebase other stash\" (phase 13)."
  echo "Afterwards delete C:\\HistqQA\\exit and the m4-exit-* state folders in the VM."
  exit_m4_manual
}

# exit_m4_probe <kind> <file> [args...]: the exit-m4 checks done here (spec, reflog, author, focus, recolour, save).
exit_m4_probe() {
  python3 -I - "$@" <<'PY'
import hashlib
import json
import statistics
import sys

kind, path, args = sys.argv[1], sys.argv[2], sys.argv[3:]
with open(path, encoding="utf-8-sig") as f:
    probe = json.load(f)
failed = False


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


def number(value):
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) else None


def check_ok():
    check(probe.get("ok") is True, f"ok: {json.dumps(probe.get('ok'))}" + (
        f"  error: {probe.get('error')}" if probe.get("error") else ""))


def check_editor(spec):
    """The run is the planned one (path and steps, blank ones skipped as the app does), ok, and not refused."""
    want_path, want_steps = spec.split(":", 1)
    want = [s.strip() for s in want_steps.split(";") if s.strip()]
    got = [s.get("step") for s in probe.get("steps") or []]
    check(probe.get("path") == want_path and got == want,
          f"the planned run: path {json.dumps(probe.get('path'))}, steps {';'.join(str(s) for s in got)}")
    check_ok()
    check(probe.get("refused") is None,
          f"not refused: {json.dumps(probe.get('refused'))}" + (f" ({probe.get('message')})" if probe.get("message") else ""))
    print(f"INFO  openToTextMs: {probe.get('openToTextMs')} (measurement only)")
    return want


if kind == "spec":
    check(probe.get("spec") == args[0], f"spec is the planned one: {json.dumps(probe.get('spec'))}")
elif kind == "reflog":
    check(probe.get("spec") == args[0], f"spec is the planned one: {json.dumps(probe.get('spec'))}")
    check_ok()
    runs = probe.get("runs") or []
    for index, run in enumerate(runs, 1):
        print(f"INFO  run {index}: firstRowsMs={run.get('firstRowsMs')} doneMs={run.get('doneMs')} rows={run.get('rows')}")
    print(f"INFO  medianFirstRowsMs: {probe.get('medianFirstRowsMs')} (no gate)")
    rows = [run.get("rows") for run in runs]
    check(bool(rows) and all((number(r) or 0) > 0 for r in rows), f"every run lists entries: rows {rows}")
elif kind == "author":
    check(str(probe.get("email") or "").strip().lower() == args[0].lower(),
          f"filtered by the planned author: {json.dumps(probe.get('email'))} ({probe.get('name')})")
    check_ok()
    check(probe.get("claims") is True, f"claims: {json.dumps(probe.get('claims'))}")
    rows, dimmed = number(probe.get("rows")), number(probe.get("dimmed"))
    check(rows is not None and dimmed is not None and 0 < dimmed < rows, f"other authors' rows dimmed: {dimmed} of {rows}")
    print(f"INFO  redrawMs: {probe.get('redrawMs')}  faded: {probe.get('faded')}")
elif kind == "focus":
    check_ok()
    lines = number(probe.get("lineCommits"))
    check(lines is not None and lines > 0, f"the focused line has commits: {probe.get('lineCommits')} (at {probe.get('hash')})")
    print(f"INFO  redrawMs: {probe.get('redrawMs')}  rows: {probe.get('rows')}  dimmed: {probe.get('dimmed')}"
          f"  faded: {probe.get('faded')}")
elif kind == "recolour":
    spec, limit = args[0], float(args[1])
    want = check_editor(spec)
    planned = [s for s in want if s.startswith(("insert@", "delete@"))]
    keys = [s for s in probe.get("steps") or [] if str(s.get("step") or "").startswith(("insert@", "delete@"))]
    times = [number(s.get("keyToColoursMs")) for s in keys]
    for s in keys:
        print(f"INFO  {s.get('step')}: keyToPaintMs={s.get('keyToPaintMs')} keyToColoursMs={s.get('keyToColoursMs')}"
              f" undoDepth={s.get('undoDepth')}")
    complete = len(keys) == len(planned) and len(keys) > 0 and all(t is not None for t in times)
    check(complete, f"every key timed: {sum(t is not None for t in times)} of {len(planned)} keys have keyToColoursMs")
    median = statistics.median(times) if complete else None
    check(median is not None and median <= limit, f"median keyToColoursMs <= {limit:g}: {median}")
elif kind == "save":
    spec, expected = args[0], bytes.fromhex(args[1])
    digest = hashlib.sha256(expected).hexdigest()
    check_editor(spec)
    steps = probe.get("steps") or []
    saves = [i for i, s in enumerate(steps) if s.get("step") == "save"]
    save = steps[saves[0]] if saves else {}
    states = [s for s in steps[saves[0] + 1:] if s.get("step") == "state"] if saves else []
    check(save.get("saved") is True and save.get("refused") is not True,
          f"saved: {json.dumps(save.get('saved'))} refused: {json.dumps(save.get('refused'))}")
    got = (save.get("length"), str(save.get("sha256") or "").lower())
    check(got == (len(expected), digest), f"the file on disk is the expected {len(expected)} bytes ({args[1]}): "
          f"length {got[0]}, sha256 {got[1] or None}" + ("" if got == (len(expected), digest) else f" != {digest}"))
    check(save.get("bytesEqualDisk") is True, f"save: editor text equals disk: {json.dumps(save.get('bytesEqualDisk'))}")
    state = states[-1] if states else {}
    check(state.get("bytesEqualDisk") is True and str(state.get("sha256") or "").lower() == digest,
          f"state after the save: bytesEqualDisk {json.dumps(state.get('bytesEqualDisk'))}, same sha256: "
          f"{str(state.get('sha256') or '').lower() == digest}")
else:
    print(f"FAIL  unknown check '{kind}'")
    failed = True
sys.exit(1 if failed else 0)
PY
}

# exit_m4_check <check> <file> <spec>: one run's check (see exit_m4_runs); exits 1 on a FAIL.
exit_m4_check() {
  local check="$1" file="$2" spec="$3"
  case "$check" in
    tool:*) exit_m4_probe spec "$file" "$spec" && check_tool "$file" "${check#tool:}" ;;
    reflog) exit_m4_probe reflog "$file" "$spec" ;;
    author) exit_m4_probe author "$file" "$spec" ;;
    focus) exit_m4_probe focus "$file" ;;
    recolour:*) exit_m4_probe recolour "$file" "$spec" "${check#recolour:}" ;;
    save:*) exit_m4_probe save "$file" "$spec" "${check#save:}" ;;
    oprun) exit_m4_probe spec "$file" "$spec" && check_oprun "$file" ;;
    *) die "unknown exit check '$check'" ;;
  esac
}

exit_m4() {
  [ $# -eq 1 ] || usage
  local dir="$1" passed=0 failures="" total=0
  local name fixture probe check prep rest spec file out
  [ -d "$dir" ] || die "no such folder: $dir"
  while IFS='|' read -r name fixture probe check prep rest <&3; do
    [ -n "$name" ] || continue
    total=$((total + 1))
    # The first flag's value: the spec the probe's JSON records.
    spec="${rest#*|}"
    spec="${spec%%|*}"
    file="$dir/$name.json"
    echo "== $name ($name.json from fx-$fixture's $probe)"
    if [ ! -f "$file" ]; then
      echo "FAIL  $name: missing $file"
      failures="$failures $name"
      continue
    fi
    # A subshell: a FAIL (exit 1, or die in a checker) ends only this check.
    if out="$( (exit_m4_check "$check" "$file" "$spec") 2>&1)"; then
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "PASS  $name"
      passed=$((passed + 1))
    else
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "FAIL  $name"
      failures="$failures $name"
    fi
  done 3< <(exit_m4_runs)
  echo
  if [ -n "$failures" ]; then
    echo "exit-m4: FAIL, $passed of $total passed; failed:$failures"
  else
    echo "exit-m4: PASS, $passed of $total passed"
  fi
  exit_m4_manual
  [ -z "$failures" ]
}

# The M5 exit run (phase 10). VM facts from phases 1-9 Results: Windows VM 2's user thi is an administrator, so sshd
# reads C:\ProgramData\ssh\administrators_authorized_keys; sshd listens on 127.0.0.1 and ::1 only, starts by hand
# (Start-Service sshd, admin), runs Git's bash as DefaultShell; host localhost; remote URL
# ssh://thi@localhost/C:/HistqQA/remote.git. The QA key C:\Users\thi\.ssh\histq-qa-m5x is made by ssh-keygen in the VM
# (setup); -HistqSshProbe m5x-ssh makes its own histq-qa-m5x-ssh. The seeded profile's id, checked in profile-commit:
m5_profile_id='3F2B6A10-4C1D-4E8F-9A7B-1C2D3E4F5A6B'
m5_git="\$g='C:\Program Files\Git\cmd\git.exe'; "
m5_admin_keys='C:\ProgramData\ssh\administrators_authorized_keys'

# The M5 exit run's probe runs in VM order (each run's "needs" line says the state it expects), fields split at "|":
# the result's name (<results-dir>/<name>.json), the fixture (fx-<fixture>.zip, its folder <fixture>; - for none: no
# tab), the file copied back from <stateDir>\Probes, the check, the prep (see exit_m5_prep) and the probe's flags as
# flag|value pairs (the first value is the spec its JSON records: a probe's name, the trusted host, op-run's steps).
# Checks: ssh and ssh-connect (check-ssh; ssh-connect with ssh.json), netenv, credential, hints:<kind>[,trust]
# (check-hints on "fetch origin" and fetch-all), trusted and refused:<kind> (check-trust), fetch and fetch-proxy
# (check-fetch), autofetch (check-autofetch, the pulled hash from autofetch-pulled.txt) and commit (the seeded profile
# bound, HEAD moved).
exit_m5_runs() {
  cat <<'RUNS'
ssh|-|ssh.json|ssh|ssh-free|-HistqSshProbe|m5x-ssh
ssh-connect|-|ssh-connect.json|ssh-connect|ssh-connect|-HistqSshProbeConnect|m5x-ssh
network|-|network.json|netenv|netenv-copy|-HistqNetEnvProbe|m5x
credential|-|credential.json|credential|-|-HistqCredentialProbe|m5x
hints-unknown|ops|op-run.json|hints:HostKey,trust|origin-ssh|-HistqOpRun|fetch origin;fetch-all|-HistqSshKey|C:\Users\thi\.ssh\histq-qa-m5x
trust-host|-|trust-host.json|trusted|-|-HistqTrustHost|localhost
fetch|ops|op-run.json|fetch|origin-ssh|-HistqOpRun|remote-tags origin;fetch-tag origin qa-remote-only;fetch-all prune;bg-fetch|-HistqSshKey|C:\Users\thi\.ssh\histq-qa-m5x
fetch-proxy|ops|op-run.json|fetch-proxy|proxy|-HistqOpRun|bg-fetch|-HistqSshKey|C:\Users\thi\.ssh\histq-qa-m5x
autofetch|ops|autofetch.json|autofetch|autofetch|-HistqAutoFetchSeconds|20
profile-commit|wip|op-run.json|commit|commit|-HistqOpRun|state;commit;state
hints-changed|ops|op-run.json|hints:HostKeyChanged|changed-key|-HistqOpRun|fetch origin;fetch-all|-HistqSshKey|C:\Users\thi\.ssh\histq-qa-m5x
trust-changed|-|trust-host.json|refused:KeyChanged|-|-HistqTrustHost|localhost
hints-auth|ops|op-run.json|hints:Auth|auth|-HistqOpRun|fetch origin;fetch-all|-HistqSshKey|C:\Users\thi\.ssh\histq-qa-m5x
RUNS
}

# The file names exit-m5 expects in its results folder, one per line: every run's <name>.json and the autofetch run's
# autofetch-pulled.txt (the remote commit its first tick must pull, known only in the VM).
exit_m5_expected() {
  local name rest
  while IFS='|' read -r name rest; do
    [ -n "$name" ] && echo "$name.json"
  done < <(exit_m5_runs)
  echo autofetch-pulled.txt
}

# exit_m5_profiles <signing json> <signByDefault>: the seeded profiles.json, one default profile "QA M5" whose ssh key
# is histq-qa-m5x (a profile needs every key, "signing" too, or the store reads nothing).
exit_m5_profiles() {
  printf '{"profiles":[{"id":"%s","name":"QA M5","color":"#3A8EE5","identity":{"name":"Histq QA M5","email":"qa-m5@histq.invalid"},"signing":%s,"signByDefault":%s,"ssh":{"keyFile":{"path":"C:\\\\Users\\\\thi\\\\.ssh\\\\histq-qa-m5x"}}}],"repoProfiles":{},"defaultProfileID":"%s"}' \
    "$m5_profile_id" "$1" "$2" "$m5_profile_id"
}

# exit_m5_needs <name>: the VM state a run expects (so one run can be repeated after a fix round).
exit_m5_needs() {
  case "$1" in
    ssh) echo "sshd running; no histq-qa-m5x-ssh key (the prep deletes a leftover one)" ;;
    ssh-connect) echo "the ssh run's state folder kept (its known_hosts); histq-qa-m5x-ssh.pub authorized (admin line)" ;;
    network) echo "sshd running; the real known_hosts has no localhost line (before trust-host)" ;;
    credential) echo "nothing (Credential Manager in the exec session)" ;;
    hints-unknown) echo "sshd running; histq-qa-m5x authorized (setup); no localhost line in the real known_hosts" ;;
    trust-host) echo "sshd running; no localhost line in the real known_hosts (Trust Host writes the real one)" ;;
    fetch | fetch-proxy) echo "sshd running; histq-qa-m5x authorized; localhost trusted (after trust-host); remote.git as set up" ;;
    autofetch) echo "as fetch; the prep moves remote.git's main one commit on (written to pulled.txt)" ;;
    profile-commit) echo "histq-qa-m5x (the profile's SSH signing key); no sshd needed" ;;
    hints-changed) echo "sshd running; localhost trusted (the prep saves known_hosts, then swaps in a wrong ed25519 key)" ;;
    trust-changed) echo "hints-changed's known_hosts (the wrong key) left as it is" ;;
    hints-auth) echo "sshd running; the prep restores the trusted known_hosts; histq-qa-m5x NOT authorized (admin line)" ;;
  esac
}

# exit_m5_keys_add <pub>: the admin PowerShell appending the key in <pub> to administrators_authorized_keys ($f) on a
# line of its own: a newline first when the file does not end with one; a missing file is created with sshd's ACL
# (SYSTEM and Administrators full control, inheritance off). A .pub without a key stops it, nothing written.
exit_m5_keys_add() {
  printf '%s' "\$f='$m5_admin_keys'; \$k=([string](Get-Content -TotalCount 1 '$1')).Trim(); "
  printf '%s' "if (\$k -cnotmatch '^\S+\s+[A-Za-z0-9+/=]{20,}(\s|\$)') { throw '$1 holds no public key: $m5_admin_keys left as it is' }; "
  printf '%s' "if (Test-Path \$f) { \$x=[IO.File]::ReadAllBytes(\$f); if (\$x.Length -gt 0 -and \$x[-1] -ne 10) { [IO.File]::AppendAllText(\$f, [string][char]10) } } "
  printf '%s' "else { New-Item -ItemType File -ErrorAction Stop \$f | Out-Null; icacls \$f /inheritance:r /grant SYSTEM:F /grant Administrators:F | Out-Null; "
  printf '%s' "if (\$LASTEXITCODE) { Remove-Item -Force \$f; throw \"icacls failed on \$f\" } }; Add-Content -Encoding ascii \$f \$k"
}

# exit_m5_pub_field <ps path expr>: the admin PowerShell setting $b to the base64 key field of that .pub; one that has
# none (missing, empty, a single token) stops it before administrators_authorized_keys is touched.
exit_m5_pub_field() {
  printf '%s' "\$b=(([string](Get-Content -TotalCount 1 $1)).Trim() -split '\s+')[1]; "
  printf '%s' "if ([string]\$b -cnotmatch '^[A-Za-z0-9+/=]{20,}\$') { throw ('no key field in ' + $1 + ': $m5_admin_keys left as it is') }; "
}

# exit_m5_keys_drop <condition>: the admin PowerShell dropping the lines of administrators_authorized_keys ($f) whose
# blank-split fields $w meet <condition>; it rewrites the file only when a line matched and the kept ones are all the
# others, after a copy to $f.m5x-bak (removed by Cleanup's admin line).
exit_m5_keys_drop() {
  printf '%s' "if (Test-Path \$f) { \$a=@([IO.File]::ReadAllLines(\$f)); "
  printf '%s' "\$m=@(\$a | Where-Object { \$w=@(\$_.Trim() -split '\s+'); $1 }); "
  printf '%s' "\$r=@(\$a | Where-Object { \$w=@(\$_.Trim() -split '\s+'); -not ($1) }); "
  printf '%s' "if (\$m.Count -ge 1) { if (\$r.Count -ne \$a.Count - \$m.Count) { throw \"line counts disagree: \$f left as it is\" }; "
  printf '%s' "Copy-Item -Force -ErrorAction Stop \$f \"\$f.m5x-bak\"; [IO.File]::WriteAllLines(\$f, [string[]]\$r) }; "
  printf '%s' "\"administrators_authorized_keys: \$(\$m.Count) of \$(\$a.Count) line(s) dropped\" }; "
}

# exit_m5_admin <prep>: the admin step a run needs first (vmpal_exec_admin); nothing for most.
exit_m5_admin() {
  case "$1" in
    ssh-connect)
      exit_m5_keys_add 'C:\Users\thi\.ssh\histq-qa-m5x-ssh.pub' ;;
    auth)
      printf '%s' "\$f='$m5_admin_keys'; "
      exit_m5_pub_field "'C:\Users\thi\.ssh\histq-qa-m5x.pub'"
      exit_m5_keys_drop "\$w[1] -ceq \$b" ;;
  esac
}

# exit_m5_prep <prep> <root> <state> <fixture>: the PowerShell a run's ps line does before the launch.
exit_m5_prep() {
  local prep="$1" root="$2" state="$3" repo="$2\\$4"
  local origin="& \$g -C $repo remote set-url origin ssh://thi@localhost/C:/HistqQA/remote.git; "
  local seed="New-Item -ItemType Directory -Force $state | Out-Null; "
  case "$prep" in
    -) ;;
    ssh-free) printf '%s' "Remove-Item C:\Users\thi\.ssh\histq-qa-m5x-ssh, C:\Users\thi\.ssh\histq-qa-m5x-ssh.pub -ErrorAction SilentlyContinue; " ;;
    ssh-connect) printf '%s' "Remove-Item -Force $state\Probes\ssh-connect.json -ErrorAction SilentlyContinue; " ;;
    netenv-copy) ;;
    origin-ssh) printf '%s' "$origin" ;;
    proxy) printf '%s' "$origin& \$g -C $repo config http.proxy http://127.0.0.1:9; " ;;
    autofetch)
      printf '%s' "$origin$seed[IO.File]::WriteAllText('$state\profiles.json', '$(exit_m5_profiles '{"none":{}}' false)'); "
      printf '%s' "[IO.File]::WriteAllText('$state\preferences.json', '{\"autoFetchMinutes\":3,\"pruneOnFetch\":true}'); "
      printf '%s' "\$h=(& \$g -C C:\HistqQA\remote.git -c user.name=QA -c user.email=qa@histq.invalid commit-tree 'main^{tree}' -p main -m 'qa m5x remote commit'); "
      printf '%s' "& \$g -C C:\HistqQA\remote.git update-ref refs/heads/main \$h; [IO.File]::WriteAllText('$root\pulled.txt', \$h); " ;;
    commit)
      printf '%s' "$seed[IO.File]::WriteAllText('$state\profiles.json', '$(exit_m5_profiles '{"ssh":{"keyPath":"C:\\Users\\thi\\.ssh\\histq-qa-m5x"}}' true)'); " ;;
    changed-key)
      printf '%s' "$origin\$k=\"\$env:USERPROFILE\.ssh\known_hosts\"; "
      printf '%s' "if (-not (Test-Path C:\HistqQA\exit\known_hosts.trusted)) { Copy-Item \$k C:\HistqQA\exit\known_hosts.trusted }; "
      printf '%s' "\$b=(Get-Content C:\Users\thi\.ssh\histq-qa-m5x.pub).Split(' ')[1]; [IO.File]::WriteAllText(\$k, \"localhost ssh-ed25519 \$b\" + [char]10); " ;;
    auth)
      printf '%s' "${origin}Copy-Item -Force C:\HistqQA\exit\known_hosts.trusted \"\$env:USERPROFILE\.ssh\known_hosts\"; " ;;
    *) die "unknown exit prep '$prep'" ;;
  esac
}

# The checks exit-m5 does not do: the interactive, CI and VM-side items of the M5 exit list (phase 10's Phase verify).
exit_m5_manual() {
  cat <<'NOTE'
Not checked here (phase 10's Phase verify; record each in its ## Results). vm-install.ps1 stops every running Histq
before it installs, so finish each real-click item and close its window before the next probe run:
  (1) CI: the M5 part of NetworkTokenTests (gate/env, fetch/fetchAll) and the GitInvocation network tests green in the
    MAC chain and on both CI archs; in the CI test log (x64 and ARM64) the WindowsGit probes (a)
    TokenHelperAnswersItsHostOnly, (b1) BackgroundFetchHelpersFillNothingQuickly, (b2)
    BackgroundFetchUnauthorizedFailsAsAuthQuickly, (c) PushHookSeesNoToken, (d) BackgroundFetchSshCommandRunsResolvedSsh
    and SshCommandRunsResolvedSsh passed.
  (1) Generate Key (UI path; after trust-host, before hints-changed): launch on an emptied state folder with
    -HistqOpenSettings ssh, Generate Key with ~\.ssh\histq-qa-m5x-ui and comment histq-qa-m5x-ui (Cleanup's sweep finds its line by it): the dialog shows its ssh-ed25519 public key;
    ssh-keygen -y -f matches the .pub; Get-Acl: protected, one FullControl rule for thi; (admin) its .pub appended to
    administrators_authorized_keys (ssh-connect's admin line with histq-qa-m5x-ui.pub), then
      & C:\Windows\System32\OpenSSH\ssh.exe -o BatchMode=yes -o IdentitiesOnly=yes -i $env:USERPROFILE\.ssh\histq-qa-m5x-ui thi@localhost exit
    exits 0 with the known_hosts Trust Host wrote (no prompt, no host key question).
  (3) Phase 8 by real clicks (after trust-host, before hints-changed; README VM chain 5b): a fresh fx-ops copy with the
    ssh origin and the autofetch run's seeds (profile QA M5, autoFetchMinutes 3, pruneOnFetch on), launched with
    -HistqAutoFetchSeconds 20 -HistqOpenSettings general on its own state folder: Settings > General, Fetch
    automatically 3 -> 5 min, then Off; copy that Probes\autofetch.json OUTSIDE the results folder and grade it with
      qa-data.sh check-autofetch <file> --rescheduled 5 --stopped
    (no tick in the 2 min after Off). Sync > Fetch and origin/main's menu > Fetch origin each pull a new
    remote commit (commit-tree + update-ref on C:\HistqQA\remote.git, as the autofetch prep does), no prompt window.
    Tags: Tag actions > Check Remote Tags shows qa-remote-only dimmed "On origin, not in this repo" with Fetch; the
    Remote Only / Local Only / All Tags filters; Fetch on the row creates refs/tags/qa-remote-only.
  (3) Phase 9 by real clicks on a fresh fx-ops copy with the ssh origin (README VM chain 5b), each in the state its
    probe run left: after hints-unknown (localhost untrusted), origin/main's menu > Fetch origin -> the toast's hint
    and "Trust Host..." -> dialog "Unknown host", localhost, ssh-rsa / ecdsa-sha2-nistp256 / ssh-ed25519 fingerprints
    equal to ssh-keygen -lf C:\ProgramData\ssh\ssh_host_<type>_key.pub -> Trust Host -> the retry fetches; then
    ssh-keygen -R localhost, so trust-host starts untrusted. After trust-changed: Fetch origin -> the changed-key
    toast, no Trust Host action, known_hosts unchanged. After hints-auth: Sync > Fetch -> the sign-in toast.
  (4) Profile identity + SSH-signed commit, after profile-commit (in the VM, $g as in the ps lines):
      & $g -C C:\HistqQA\exit\profile-commit\wip log -1 --format='%an <%ae>|%cn <%ce>'
    -> Histq QA M5 <qa-m5@histq.invalid> both; then
      [IO.File]::WriteAllText('C:\HistqQA\exit\allowed_signers', 'qa-m5@histq.invalid ' + (Get-Content C:\Users\thi\.ssh\histq-qa-m5x.pub) + [char]10)
      & $g -C C:\HistqQA\exit\profile-commit\wip -c gpg.ssh.allowedSignersFile=C:/HistqQA/exit/allowed_signers verify-commit HEAD
    -> Good "git" signature for qa-m5@histq.invalid with ED25519 key, exit 0.
  (5) Regression, the M4 perf gates with auto-fetch, before Setup or after Cleanup (exit-m4-plan's last step deletes
    C:\HistqQA\exit, which holds hints-auth's known_hosts.trusted, item (4)'s repo and the known_hosts markers
    Cleanup restores from): repeat exit-m4-plan's runs tool-history, tool-blame and editor-recolour twice, each time
    into its own fresh folder outside this results folder (qa-data.sh exit-m4-plan <folder> prints their fetch lines
    for it):
      off:  in each ps line, right before $f=..., add
              New-Item -ItemType Directory -Force <its state folder> | Out-Null; [IO.File]::WriteAllText('<its state folder>\preferences.json', '{"autoFetchMinutes":0}');
      on:   append ,'-HistqAutoFetchSeconds','"20"' to the ps line's -AppArgs (the default 3-minute interval is an
            offered one, so the timer then runs every 20 s).
    Grade each folder with qa-data.sh exit-m4 <folder>: those three runs must PASS (history <= 160 ms, blame <= 100
    ms, recolour median <= 350 ms); it reports its other runs as missing (expected here, not a failure of this item).
    After closing a streaming history on big-1m: no git process left apart from a running auto-fetch (Get-Process git).
  (6) No credential prompt or GCM window on screen during and after the ssh runs (vmpal_tree); cmdkey /list lists no
    Histq/ target; no histq-qa-* key left in %USERPROFILE%\.ssh after cleanup; no crash.log in any m5-exit-* state
    folder (each run's crash line); no git, ssh, histq-askpass or git-credential-manager process left; du of
    C:\HistqQA before (setup) and after (cleanup) recorded; sshd stopped (Get-Service sshd: Stopped, StartType Manual).
NOTE
}

exit_m5_plan() {
  [ $# -le 1 ] || usage
  local dir="${1-$HOME/Downloads/HistqQA-probes/m5-exit}" count index=0
  # The "First:" line's rm -rf is run as printed: no empty folder, /, $HOME or a quote that ends its quoting.
  while [ "${dir%/}" != "$dir" ]; do dir="${dir%/}"; done
  case "$dir" in
    "" | "${HOME%/}" | *"'"*)
      echo "qa-data: refused results folder '${1-}': empty, /, \$HOME or holding a single quote (its rm -rf line is run as printed)" >&2
      exit 2 ;;
  esac
  local name fixture probe check prep rest state root args flags flag value admin
  local du="'{0:N0} bytes' -f (Get-ChildItem C:\HistqQA -Recurse -Force -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum"
  local ssh="\$s=\"\$env:USERPROFILE\.ssh\"; "
  count="$(exit_m5_runs | grep -c .)"
  echo "M5 exit run: $count probe runs in Windows VM 2 on the phase 10 CI build (README.md, VM chain), then:"
  echo "  windows/scripts/qa-data.sh exit-m5 $dir"
  echo "Fixtures (on the Mac): windows/scripts/qa-data.sh fixtures ~/Downloads/HistqQA-data ops wip; copy fx-ops.zip and"
  echo "  fx-wip.zip to 'Windows VM 2:C:\\HistqQA\\data'."
  echo "Each run: its \"admin\" line (when it has one) goes first to Windows VM 2's vmpal_exec_admin; its \"ps\" line is"
  echo "  one PowerShell argument, given as is (no Mac shell quoting) to vmpal_exec: command powershell.exe, args"
  echo "  -NoProfile -ExecutionPolicy Bypass -Command <ps>, timeoutSeconds 1800; replace <RUN> with the CI run id (the"
  echo "  build unzipped in Downloads\\Histq-win-<RUN>\\<RUN>, with vm-install.ps1 beside its app folder). It empties the"
  echo "  run's state folder (C:\\HistqQA\\state\\m5-exit-<name>; ssh-connect reuses the ssh run's) and unzips a fresh"
  echo "  fixture first. Then its \"fetch\" line(s), then its \"crash\" line (expect no output). PowerShell 5 Start-Process"
  echo "  splits an argument at spaces: every -AppArgs value is passed as '\"<value>\"' (\"fetch origin;fetch-all\" whole)."
  # A fresh folder each round: a run that writes no probe file must be missing, never graded from an older round, and
  # exit-m5 refuses a folder holding any other file (incoming copies land beside it, not in it).
  # Only this plan's own file names are removed, never the folder: a results dir given by mistake loses nothing else.
  local names
  names=$(exit_m5_expected | tr '\n' ' ')
  echo "  First: mkdir -p '$dir' '$dir-incoming' && (cd '$dir' && rm -f $names) && (cd '$dir-incoming' && rm -f $names)"
  echo
  echo "Setup (VM; facts from phase 1: sshd on 127.0.0.1 and ::1, Git's bash as DefaultShell, thi an administrator):"
  echo "  du:    $du"
  echo "  admin: Start-Service sshd"
  printf '  ps:    %s' "$m5_git$ssh"
  # Setup owns the real known_hosts (and known_hosts.old) only through its marker C:\HistqQA\exit\m5x-<name>.state:
  # "saved" (moved to <name>.m5x-saved) or "none" (there was none); Cleanup acts on known_hosts only from it.
  printf '%s' "foreach (\$n in 'known_hosts', 'known_hosts.old') { if ((Test-Path \"C:\HistqQA\exit\m5x-\$n.state\") -or (Test-Path \"\$s\\\$n.m5x-saved\")) { "
  printf '%s' "throw \"C:\HistqQA\exit\m5x-\$n.state or \$s\\\$n.m5x-saved exists: run Cleanup before repeating Setup (a .m5x-saved copy without its marker: move it back to \$n by hand)\" } }; "
  printf '%s' "Remove-Item -Recurse -Force C:\HistqQA\exit, C:\HistqQA\fx-src\ops, C:\HistqQA\remote.git, C:\HistqQA\state\m5-exit-*, \"\$s\histq-qa-m5x*\" -ErrorAction SilentlyContinue; "
  printf '%s' "New-Item -ItemType Directory -Force \$s, C:\HistqQA\exit | Out-Null; "
  printf '%s' "foreach (\$n in 'known_hosts', 'known_hosts.old') { if (Test-Path \"\$s\\\$n\") { Move-Item -ErrorAction Stop \"\$s\\\$n\" \"\$s\\\$n.m5x-saved\"; \$v='saved' } else { \$v='none' }; "
  printf '%s' "Set-Content -Encoding ascii -ErrorAction Stop \"C:\HistqQA\exit\m5x-\$n.state\" \$v }; "
  printf '%s' "Expand-Archive -Force C:\HistqQA\data\fx-ops.zip C:\HistqQA\fx-src; "
  printf '%s' "& \$g clone -q --bare C:\HistqQA\fx-src\ops\.git\origin.git C:\HistqQA\remote.git; & \$g -C C:\HistqQA\remote.git tag qa-remote-only main; "
  printf '%s' "& \$g -C C:\HistqQA\remote.git branch -D feature; "
  printf '%s\n' "& C:\Windows\System32\OpenSSH\ssh-keygen.exe -q -t ed25519 -N '\"\"' -C histq-qa-m5x -f \"\$s\histq-qa-m5x\""
  printf '  admin: %s\n' "$(exit_m5_keys_add 'C:\Users\thi\.ssh\histq-qa-m5x.pub')"
  echo "  (The real known_hosts must have no localhost line until trust-host: Setup sets known_hosts and known_hosts.old"
  echo "  aside as <name>.m5x-saved and records it in C:\\HistqQA\\exit\\m5x-<name>.state; Cleanup restores them from that"
  echo "  marker only. Setup stops while a marker or a set-aside copy is still there: run Cleanup first.)"
  while IFS='|' read -r name fixture probe check prep rest <&3; do
    [ -n "$name" ] || continue
    index=$((index + 1))
    state="C:\\HistqQA\\state\\m5-exit-$name"
    [ "$prep" = ssh-connect ] && state="C:\\HistqQA\\state\\m5-exit-ssh"
    root="C:\\HistqQA\\exit\\$name"
    # vm-install joins -AppArgs with spaces: every probe value is quoted for Histq.exe's own command line.
    args="'-HistqStateDir','$state'"
    [ "$fixture" = - ] || args="$args,'-HistqOpen','$root\\$fixture'"
    flags="$rest"
    while [ -n "$flags" ]; do
      flag="${flags%%|*}"
      flags="${flags#*|}"
      value="${flags%%|*}"
      if [ "$value" = "$flags" ]; then flags=""; else flags="${flags#*|}"; fi
      args="$args,'$flag','\"$value\"'"
    done
    echo
    if [ "$fixture" = - ]; then
      echo "[$index/$count] $name  (no fixture, check $check)"
    else
      echo "[$index/$count] $name  (fx-$fixture.zip, check $check)"
    fi
    echo "  needs: $(exit_m5_needs "$name")"
    admin="$(exit_m5_admin "$prep")"
    [ -z "$admin" ] || echo "  admin: $admin"
    printf '  ps:    '
    if [ "$prep" != ssh-connect ]; then
      if [ "$fixture" = - ]; then
        printf 'Remove-Item -Recurse -Force %s -ErrorAction SilentlyContinue; ' "$state"
      else
        printf 'Remove-Item -Recurse -Force %s, %s -ErrorAction SilentlyContinue; ' "$root" "$state"
        printf '%sExpand-Archive -Force C:\\HistqQA\\data\\fx-%s.zip %s; ' "$m5_git" "$fixture" "$root"
      fi
    fi
    exit_m5_prep "$prep" "$root" "$state" "$fixture"
    if [ "$check" = autofetch ]; then
      # The app stays up (no probe quits it): a job closes its window once autofetch.json has a tick that ran (the
      # first one does the pull and the prune), or after 5 minutes.
      printf '%s' "\$c=Start-Job -ArgumentList '$state\Probes\autofetch.json' -ScriptBlock { param(\$p) \$end=(Get-Date).AddMinutes(5); "
      printf '%s' "while ((Get-Date) -lt \$end) { Start-Sleep -Seconds 5; try { if (@((Get-Content -Raw -ErrorAction Stop \$p | ConvertFrom-Json) | Where-Object { \$_.result -eq 'ran' }).Count -ge 1) { break } } catch { } }; "
      printf '%s' "Start-Sleep -Seconds 2; Get-Process Histq -ErrorAction SilentlyContinue | ForEach-Object { [void]\$_.CloseMainWindow() } }; "
    fi
    printf '$f="$env:USERPROFILE\\Downloads\\Histq-win-<RUN>\\<RUN>"; & $f\\vm-install.ps1 -Folder $f -Wait -AppArgs %s' "$args"
    [ "$check" = autofetch ] && printf '; Remove-Job -Force $c'
    # The Mac's shell guard blocks the net env probe's own file name: the VM copies it to <probe> first.
    [ "$prep" = netenv-copy ] && printf '; Copy-Item -Force %s\\Probes\\netenv.json %s\\Probes\\%s' "$state" "$state" "$probe"
    # A refused trust is the expected outcome and Histq exits 1 on it: the line exits 0, its probe file grades it.
    case "$check" in refused:*) printf '; exit 0' ;; esac
    printf '\n'
    case "$check" in
      refused:*) echo "         (Histq exits 1 on the refusal, as expected: the line ends with exit 0; trust-host.json grades it)" ;;
    esac
    if [ "$check" = autofetch ]; then
      echo "         (if the window is still up after 6 minutes, close it with vmpal_act key alt+f4; autofetch.json is"
      echo "         rewritten after every event, so it is whole either way)"
    fi
    printf "  fetch: rm -f '%s/%s.json' '%s-incoming/%s' && \"\$VMPAL\" --cli cp 'Windows VM 2:%s\\\\Probes\\\\%s' '%s-incoming/' && mv '%s-incoming/%s' '%s/%s.json'\n" \
      "$dir" "$name" "$dir" "$probe" "$state" "$probe" "$dir" "$dir" "$probe" "$dir" "$name"
    if [ "$check" = autofetch ]; then
      printf "  fetch: rm -f '%s/autofetch-pulled.txt' '%s-incoming/pulled.txt' && \"\$VMPAL\" --cli cp 'Windows VM 2:%s\\\\pulled.txt' '%s-incoming/' && mv '%s-incoming/pulled.txt' '%s/autofetch-pulled.txt'\n" \
        "$dir" "$dir" "$root" "$dir" "$dir" "$dir"
    fi
    printf '  crash: "$VMPAL" --cli exec "Windows VM 2" --timeout 1m -- powershell.exe -NoProfile -Command '
    printf '"Get-Content %s\\Logs\\crash.log -ErrorAction SilentlyContinue"\n' "$state"
  done 3< <(exit_m5_runs)
  echo
  echo "Cleanup (VM), after the manual items below:"
  # The admin line first (it reads the .pub files the ps line deletes); sshd is stopped even when it throws.
  printf '  admin: %s' "\$f='$m5_admin_keys'; try { \$d=@(); foreach (\$n in 'histq-qa-m5x', 'histq-qa-m5x-ssh', 'histq-qa-m5x-ui') { "
  printf '%s' "\$p=\"C:\Users\thi\.ssh\\\$n.pub\"; if (Test-Path \$p) { $(exit_m5_pub_field "\$p")\$d+=\$b } }; "
  exit_m5_keys_drop "(\$d -ccontains \$w[1]) -or (\$w[2] -clike 'histq-qa-m5x*')"
  printf '%s\n' "Remove-Item -Force \"\$f.m5x-bak\" -ErrorAction SilentlyContinue } finally { Stop-Service sshd; Get-Service sshd | Select-Object Status, StartType }"
  printf '  ps:    %s' "$ssh"
  printf '%s' "Remove-Item -Force \"\$s\histq-qa-m5x*\" -ErrorAction SilentlyContinue; "
  printf '%s' "foreach (\$n in 'known_hosts', 'known_hosts.old') { \$m=\"C:\HistqQA\exit\m5x-\$n.state\"; \$v=''; if (Test-Path \$m) { \$v=([string](Get-Content -TotalCount 1 \$m)).Trim() }; "
  printf '%s' "if (\$v -eq 'saved' -and (Test-Path \"\$s\\\$n.m5x-saved\")) { Remove-Item -Force \"\$s\\\$n\" -ErrorAction SilentlyContinue; Move-Item -ErrorAction Stop \"\$s\\\$n.m5x-saved\" \"\$s\\\$n\"; Remove-Item \$m } "
  printf '%s' "elseif (\$v -eq 'none') { Remove-Item -Force \"\$s\\\$n\" -ErrorAction SilentlyContinue; Remove-Item \$m } "
  printf '%s' "elseif (Test-Path \"\$s\\\$n.m5x-saved\") { \"note: \$n left as it is (marker '\$v'); \$s\\\$n.m5x-saved is the copy Setup set aside: move it back by hand\" } "
  printf '%s' "elseif (\$v) { \"note: \$n left as it is (marker '\$v', no set-aside copy)\" } else { \"note: no Setup marker for \$n (\$m): \$n left as it is\" } }; "
  printf '%s' "Remove-Item -Recurse -Force C:\HistqQA\exit, C:\HistqQA\remote.git, C:\HistqQA\state\m5-exit-* -ErrorAction SilentlyContinue; "
  printf '%s\n' "cmdkey /list | Select-String Histq/; Get-Process git, ssh, histq-askpass, git-credential-manager -ErrorAction SilentlyContinue; 'clean'"
  echo "         (expect no cmdkey line, no process and, on the first run, no note, then clean and exit 0; safe to run again. C:\\HistqQA\\fx-src\\ops, Setup's fresh"
  echo "         fx-ops copy, is kept: the remote-ssh steps of earlier phases clone C:\\HistqQA\\remote.git from it)"
  echo "  du:    $du"
  echo "  Then the VM chain's step 7 (builds, Downloads zips) and rm -rf '$dir-incoming' on the Mac."
  echo
  exit_m5_manual
}

# exit_m5_probe <kind> <file> [args...]: the exit-m5 checks done here (name, host, netenv, credential, commit).
exit_m5_probe() {
  python3 -I - "$@" <<'PY'
import json
import re
import sys

kind, path, args = sys.argv[1], sys.argv[2], sys.argv[3:]
with open(path, encoding="utf-8-sig") as f:
    probe = json.load(f)
failed = False


def v(value):
    """A VM value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def j(value):
    return v(json.dumps(value))


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


def number(value):
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) else None


def check_ok():
    check(probe.get("ok") is True, f"ok: {j(probe.get('ok'))}" + (
        f"  error: {v(probe.get('error'))}" if probe.get("error") else ""))


def run(field):
    value = probe.get(field)
    return value if isinstance(value, dict) else {}


if kind == "name":
    check(probe.get("name") == args[0], f"the planned name: {j(probe.get('name'))}")
elif kind == "host":
    check(probe.get("host") == args[0], f"the planned host: {j(probe.get('host'))}")
elif kind == "netenv":
    check(probe.get("name") == args[0], f"the planned name: {j(probe.get('name'))}")
    check_ok()
    print(f"INFO  git: {v(probe.get('git'))}  askPass: {v(probe.get('askPass'))}  helpers: {v(probe.get('helpers'))}")
    check(probe.get("askPassExists") is True and probe.get("askPassNextToApp") is True,
          f"askpass exists next to Histq.exe: {j(probe.get('askPassExists'))}, "
          f"{j(probe.get('askPassNextToApp'))}")
    check(probe.get("fillSeeded") is True and probe.get("answered") is True,
          f"(a) the seeded token answered its host {v(probe.get('fillHost'))}: seeded "
          f"{j(probe.get('fillSeeded'))}, answered {j(probe.get('answered'))}, "
          f"exit {v(probe.get('fillExitCode'))}")
    check(probe.get("otherHostAnswered") is False,
          f"(a) nothing for another host: otherHostAnswered {j(probe.get('otherHostAnswered'))}")
    host_key, auth = run("hostKey"), run("auth")
    print(f"INFO  hostKey: {v(host_key.get('url'))} {v(host_key.get('elapsedMs'))} ms  stderrTail: {v(host_key.get('stderrTail'))}")
    check(host_key.get("kind") == "HostKey", f"background ls-remote to the untrusted sshd: {j(host_key.get('kind'))}")
    print(f"INFO  auth: {v(auth.get('url'))}  stderrTail: {v(auth.get('stderrTail'))}")
    elapsed, requests = number(auth.get("elapsedMs")), number(auth.get("requests"))
    check(auth.get("kind") == "Auth" and elapsed is not None and elapsed < 10000,
          f"background ls-remote to the 401 responder fails as Auth within 10 s: {j(auth.get('kind'))} in "
          f"{v(auth.get('elapsedMs'))} ms")
    check(requests is not None and requests >= 1, f"the responder was reached: {v(auth.get('requests'))} requests")
elif kind == "credential":
    check(probe.get("name") == args[0], f"the planned name: {j(probe.get('name'))}")
    check_ok()
    length = number(probe.get("secretLength"))
    check(probe.get("written") is True and probe.get("readEqual") is True and length is not None
          and number(probe.get("readLength")) == length,
          f"written and read back equal: written {j(probe.get('written'))}, readEqual "
          f"{j(probe.get('readEqual'))}, length {v(probe.get('readLength'))} of {v(probe.get('secretLength'))}")
    check(probe.get("found") is True, f"listed: {j(probe.get('found'))}")
    check(probe.get("overwriteEqual") is True, f"overwritten: {j(probe.get('overwriteEqual'))}")
    check(number(probe.get("deleted")) == 1 and probe.get("missing") is True,
          f"the profile's credential deleted (1) and missing after: {v(probe.get('deleted'))}, "
          f"{j(probe.get('missing'))}")
    check(probe.get("refused") is True, f"an oversized secret refused: {j(probe.get('refused'))}")
    check(probe.get("win32Error") is None and probe.get("cleanupWin32Error") is None,
          f"no Win32 error: {v(probe.get('win32Error'))} at {v(probe.get('failedStep'))}, cleanup {v(probe.get('cleanupWin32Error'))}")
elif kind == "commit":
    check_ok()
    steps = probe.get("steps") or []
    check(bool(steps) and all(s.get("result") == "ok" for s in steps),
          "every step ok: " + ", ".join(f"{v(s.get('step'))}={v(s.get('result'))}" for s in steps))
    for s in steps:
        if s.get("toast"):
            print(f"INFO  {v(s.get('step'))} toast: {v(s.get('toast'))}")
    bound = str(probe.get("profileId") or "")
    check(bound.lower() == args[0].lower(), f"the seeded profile bound: {j(probe.get('profileId'))}")
    check(probe.get("profileMissing") is not True, f"profile not missing: {j(probe.get('profileMissing'))}")
    states = [s.get("state") or {} for s in steps if s.get("step") == "state"]
    before, after = (states[0], states[-1]) if len(states) >= 2 else ({}, {})
    check(len(states) >= 2 and after.get("head") and after.get("head") != before.get("head")
          and after.get("headRef") == before.get("headRef"),
          f"the commit moved {v(before.get('headRef'))}: {v(before.get('head'))} -> {v(after.get('head'))}")
else:
    print(f"FAIL  unknown check '{kind}'")
    failed = True
sys.exit(1 if failed else 0)
PY
}

# exit_m5_check <check> <file> <spec> <dir>: one run's check (see exit_m5_runs); exits 1 on a FAIL.
exit_m5_check() {
  local check="$1" file="$2" spec="$3" dir="$4" kind hash
  case "$check" in
    ssh) exit_m5_probe name "$file" "$spec" && check_ssh "$file" ;;
    ssh-connect) exit_m5_probe name "$file" "$spec" && check_ssh "$dir/ssh.json" "$file" ;;
    netenv) exit_m5_probe netenv "$file" "$spec" ;;
    credential) exit_m5_probe credential "$file" "$spec" ;;
    hints:*)
      kind="${check#hints:}"
      exit_m4_probe spec "$file" "$spec" && check_hints "$file" --expect "fetch origin=$kind" --expect "fetch-all=$kind" ;;
    trusted) exit_m5_probe host "$file" "$spec" && check_trust "$file" --trusted ;;
    refused:*) exit_m5_probe host "$file" "$spec" && check_trust "$file" --refused "${check#refused:}" ;;
    fetch) exit_m4_probe spec "$file" "$spec" && check_fetch "$file" --pruned feature --tag qa-remote-only ;;
    fetch-proxy) exit_m4_probe spec "$file" "$spec" && check_fetch "$file" --expect-error bg-fetch=BackgroundFetchError ;;
    autofetch)
      [ -f "$dir/autofetch-pulled.txt" ] || { echo "FAIL  missing $dir/autofetch-pulled.txt (the commit to pull)"; return 1; }
      hash="$(tr -d ' \r\n' <"$dir/autofetch-pulled.txt")"
      case "$hash" in
        *[!0-9a-f]*) hash="" ;;
      esac
      [ ${#hash} -eq 40 ] || { echo "FAIL  autofetch-pulled.txt is not one 40-hex commit hash"; return 1; }
      echo "INFO  the remote commit to pull: $hash"
      check_autofetch "$file" --pulled origin/main "$hash" --pruned origin/feature ;;
    commit) exit_m4_probe spec "$file" "$spec" && exit_m5_probe commit "$file" "$m5_profile_id" ;;
    *) die "unknown exit check '$check'" ;;
  esac
}

exit_m5() {
  [ $# -eq 1 ] || usage
  local dir="$1" expected entry base unknown="" passed=0 failures="" total=0
  local name fixture probe check prep rest spec file out
  [ -d "$dir" ] || { echo "qa-data: no such folder: $dir" >&2; exit 2; }
  # Only this plan's files: a stale or misnamed one is never graded (the M4 lesson), so the folder is refused.
  expected="$(exit_m5_expected | tr '\n' ' ')"
  while IFS= read -r entry; do
    base="${entry##*/}"
    if [ "$base" = .DS_Store ]; then
      echo "WARN  ignored: $base"
    elif [ ! -f "$entry" ] || ! has_word "$base" "$expected"; then
      unknown="$unknown $base"
    fi
  done < <(find "$dir" -mindepth 1 -maxdepth 1)
  if [ -n "$unknown" ]; then
    echo "FAIL  not from exit-m5-plan's list (stale or misnamed, never graded):$unknown"
    echo "exit-m5: FAIL, $dir refused: empty it and copy the run's files again (expected: ${expected% })"
    exit 1
  fi
  while IFS='|' read -r name fixture probe check prep rest <&3; do
    [ -n "$name" ] || continue
    total=$((total + 1))
    # The first flag's value: the spec the probe's JSON records.
    spec="${rest#*|}"
    spec="${spec%%|*}"
    file="$dir/$name.json"
    if [ "$fixture" = - ]; then
      echo "== $name ($name.json from $probe)"
    else
      echo "== $name ($name.json from fx-$fixture's $probe)"
    fi
    if [ ! -f "$file" ]; then
      echo "FAIL  $name: missing $file"
      failures="$failures $name"
      continue
    fi
    # A subshell: a FAIL (exit 1, or die in a checker) ends only this check.
    if out="$( (exit_m5_check "$check" "$file" "$spec" "$dir") 2>&1)"; then
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "PASS  $name"
      passed=$((passed + 1))
    else
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "FAIL  $name"
      failures="$failures $name"
    fi
  done 3< <(exit_m5_runs)
  echo
  if [ -n "$failures" ]; then
    echo "exit-m5: FAIL, $passed of $total passed; failed:$failures"
  else
    echo "exit-m5: PASS, $passed of $total passed"
  fi
  exit_m5_manual
  [ -z "$failures" ]
}

# The M6 exit run (phase 13). VM facts from phases 1-12 Results: sshd as for M5 (loopback only, Git's bash as
# DefaultShell, thi an administrator: keys in administrators_authorized_keys); git-receive-pack runs under that
# DefaultShell (phase 1: push and a stale lease over ssh://thi@localhost/C:/... work, no --receive-pack fallback).
# Every run gets its own root C:\HistqQA\m6-exit\<name> (a fresh fx-ops copy, its own bare remotes) and its own emptied
# state folder C:\HistqQA\state\m6-exit-<name>, so one run can be repeated after a fix round. Submodules come from
# ssh://thi@localhost/C:/... URLs (git refuses file transport for submodules; the app never sets protocol.file.allow).
# The QA key C:\Users\thi\.ssh\histq-qa-m6x is made by ssh-keygen in the VM (setup); the seeded profile's id:
m6_profile_id='6C2E9A41-3B7D-4E5F-8A1C-7D2E3F4A5B6C'
m6_ssh='ssh://thi@localhost/C:/HistqQA/m6-exit'
m6_ssh_command='core.sshCommand=C:/Windows/System32/OpenSSH/ssh.exe -o BatchMode=yes -o IdentitiesOnly=yes -i C:/Users/thi/.ssh/histq-qa-m6x'

# The M6 exit run's probe runs in VM order, fields split at "|": the result's name (<results-dir>/<name>.json), the
# fixture (fx-<fixture>.zip, unzipped into the run's root as <root>\<fixture>), "open" when the app opens that folder in
# a tab (- when it runs without one), the file copied back from <stateDir>\Probes, the check, the prep (see
# exit_m6_prep) and the probe's flags as flag|value pairs (the first value is the spec its JSON records: a probe's name,
# op-run's steps, a tool walk or editor run). Checks: push (check-push), toasts (check-toasts), clone:ssh and
# clone:local, clonedialog, submodules, sync, worktree, patch (exit_m6_probe), oprun-<name> (the op-run's steps, and
# for oprun-am check-oprun too), and the exit-m4 perf gates tool:<ms> and recolour:<ms>, run again with
# -HistqAutoFetchSeconds 20 (the rows are exit-m4's own, renamed perf-*).
exit_m6_runs() {
  cat <<'RUNS'
push|ops|-|push.json|push|push|-HistqPushProbe|m6x|-HistqPushRepo|C:\HistqQA\m6-exit\push\ops|-HistqPushUrl|ssh://thi@localhost/C:/HistqQA/m6-exit/push/remote.git
clone-ssh|ops|-|clone.json|clone:ssh|clone-src|-HistqCloneProbe|m6x-ssh|-HistqCloneUrl|ssh://thi@localhost/C:/HistqQA/m6-exit/clone-ssh/remote.git|-HistqCloneDest|C:\HistqQA\m6-exit\clone-ssh\clone dir|-HistqSshKey|C:\Users\thi\.ssh\histq-qa-m6x
clone-local|ops|-|clone.json|clone:local|clone-src|-HistqCloneProbe|m6x-local|-HistqCloneUrl|C:\HistqQA\m6-exit\clone-local\remote.git|-HistqCloneDest|C:\HistqQA\m6-exit\clone-local\clone dir
clonedialog|ops|-|clonedialog.json|clonedialog|clonedialog|-HistqCloneDialogProbe|m6x|-HistqCloneUrl|ssh://thi@localhost/C:/HistqQA/m6-exit/clonedialog/remote.git|-HistqCloneDest|C:\HistqQA\m6-exit\clonedialog\my clone|-HistqSshKey|C:\Users\thi\.ssh\histq-qa-m6x
submodules|ops|open|submodules.json|submodules|submodule|-HistqSubmoduleProbe|m6x
op-run-submodules|ops|open|op-run.json|oprun-submodules|submodule-moved|-HistqOpRun|submodule-list;submodule-update sub;submodule-list;submodule-remove sub;submodule-add sub-rel ../sub.git;submodule-list
op-run-pull|ops|open|op-run.json|oprun-pull|pull|-HistqOpRun|state;fetch-refspec origin heads/main:qa-refspec;pull fastForwardOnly;state;pull-branch feature-behind fastForward;prune-if-deleted origin qa-gone;prune-if-deleted origin main;state
op-run-remotes|ops|open|op-run.json|oprun-remotes|remotes|-HistqOpRun|state;remote-add up C:\HistqQA\m6-exit\op-run-remotes\remote.git;remote-rename up upstream;remote-url upstream C:/HistqQA/m6-exit/op-run-remotes/remote.git;remote-add -x C:\HistqQA\m6-exit\op-run-remotes\remote.git;set-upstream ff-target origin/feature;remote-remove upstream;state
op-run-remote-writes|ops|open|op-run.json|oprun-remote-writes|remote-writes|-HistqOpRun|remote-add mirror C:\HistqQA\m6-exit\op-run-remote-writes\mirror.git;push-mirror mirror;fetch mirror;push-tag origin pick-stops;delete-remote-tag origin pick-stops;delete-remote-branch mirror other;rename-remote-branch mirror unmerged unmerged-renamed;delete-both feature-behind;state
op-run-tree|ops|open|op-run.json|oprun-tree|tree|-HistqOpRun|state;worktree-add ff-target C:\HistqQA\m6-exit\op-run-tree\wt one;worktree-remove C:\HistqQA\m6-exit\op-run-tree\wt one;worktree-prune;checkout-file revert-stops revert.txt;apply-patch C:\HistqQA\m6-exit\op-run-tree\unmerged.diff;state
op-run-am|ops|open|op-run.json|oprun-am|am|-HistqOpRun|state;am C:\HistqQA\m6-exit\op-run-am\unmerged-2.mbox;state;undo;state;redo;state
sync|ops|open|sync.json|sync|sync|-HistqSyncProbe|m6x
worktree|ops|open|worktree.json|worktree|-|-HistqWorktreeProbe|m6x
patch|ops|open|patch.json|patch|-|-HistqPatchProbe|m6x
toasts|ops|open|toasts.json|toasts|-|-HistqToastProbe|m6x
RUNS
  # The regression: exit-m4's perf gates, the same rows, with the auto-fetch timer every 20 s (the default 3-minute
  # interval is an offered one, so -HistqAutoFetchSeconds drives it).
  local name fixture probe check prep rest
  while IFS='|' read -r name fixture probe check prep rest; do
    case "$name" in
      tool-history | tool-blame | editor-recolour)
        echo "perf-${name#*-}|$fixture|open|$probe|$check|perf|$rest|-HistqAutoFetchSeconds|20" ;;
    esac
  done < <(exit_m4_runs)
}

# The file names exit-m6 expects in its results folder, one per line: every run's <name>.json.
exit_m6_expected() {
  local name rest
  while IFS='|' read -r name rest; do
    [ -n "$name" ] && echo "$name.json"
  done < <(exit_m6_runs)
}

# exit_m6_profiles: the seeded profiles.json, one default profile "QA M6" whose ssh key is histq-qa-m6x and which does
# not sign (a profile needs every key, "signing" too, or the store reads nothing).
exit_m6_profiles() {
  printf '{"profiles":[{"id":"%s","name":"QA M6","color":"#3A8EE5","identity":{"name":"Histq QA M6","email":"qa-m6@histq.invalid"},"signing":{"none":{}},"signByDefault":false,"ssh":{"keyFile":{"path":"C:\\\\Users\\\\thi\\\\.ssh\\\\histq-qa-m6x"}}}],"repoProfiles":{},"defaultProfileID":"%s"}' \
    "$m6_profile_id" "$m6_profile_id"
}

# exit_m6_needs <name>: the VM state a run expects (so one run can be repeated after a fix round).
exit_m6_needs() {
  case "$1" in
    push) echo "sshd running; histq-qa-m6x authorized and localhost in the real known_hosts (setup); the prep seeds profile QA M6" ;;
    clone-ssh | clonedialog) echo "sshd running; histq-qa-m6x authorized; localhost in the real known_hosts (setup)" ;;
    submodules | op-run-submodules) echo "sshd running (the prep adds the submodule over ssh); the prep seeds profile QA M6" ;;
    clone-local | op-run-* | sync | worktree | patch | toasts) echo "nothing but the fixture (local bare remotes only)" ;;
    perf-*) echo "the perf fixtures in C:\\HistqQA\\data (qa-data.sh perf-fixtures); auto-fetch on (default interval, -HistqAutoFetchSeconds 20)" ;;
  esac
}

# exit_m6_sub <url>: the PowerShell that makes the run's bare $r\sub.git (from the fixture's origin) and adds it to the
# copy $o as the submodule "sub" from <url> over ssh with raw git (histq-qa-m6x, the real known_hosts), then commits.
exit_m6_sub() {
  printf '%s' "\$k='$m6_ssh_command'; & \$g clone -q --bare \"\$o\\.git\\origin.git\" \"\$r\\sub.git\"; "
  printf '%s' "& \$g -C \$o -c \$k submodule --quiet add $1 sub; & \$g -C \$o commit -q -m 'qa m6x: add submodule sub'; "
}

# exit_m6_prep <prep> <name>: the PowerShell a run's ps line does after the unzip, before the seeds and the launch
# ($g git, $r the run's root, $o the fixture copy).
exit_m6_prep() {
  local prep="$1" name="$2"
  local url="$m6_ssh/$name"
  local bare="& \$g clone -q --bare \"\$o\\.git\\origin.git\" \"\$r\\remote.git\"; "
  # One more commit on the bare remote's main (its tree, so no file changes).
  local ahead="\$h=(& \$g -C \"\$r\\remote.git\" -c user.name=QA -c user.email=qa@histq.invalid commit-tree 'main^{tree}' -p main -m 'qa m6x remote commit'); & \$g -C \"\$r\\remote.git\" update-ref refs/heads/main \$h; "
  local origin_local="& \$g -C \$o remote set-url origin \"\$r\\remote.git\"; "
  case "$prep" in
    - | perf) ;;
    push) printf '%s' "$bare& \$g -C \$o remote set-url origin $url/remote.git; " ;;
    clone-src) printf '%s' "$bare" ;;
    clonedialog)
      exit_m6_sub "$url/sub.git"
      printf '%s' "& \$g clone -q --bare \$o \"\$r\\remote.git\"; " ;;
    submodule) exit_m6_sub "$url/sub.git" ;;
    submodule-moved)
      # The superproject records a sub.git commit the submodule's clone has not fetched yet (submodule-update fetches
      # it over ssh); origin's absolute URL makes ../sub.git resolve to the run's sub.git (a local path: git's file
      # transport, refused for submodules).
      exit_m6_sub "$url/sub.git"
      printf '%s' "\$h=(& \$g -C \"\$r\\sub.git\" -c user.name=QA -c user.email=qa@histq.invalid commit-tree 'main^{tree}' -p main -m 'qa m6x sub c2'); "
      printf '%s' "& \$g -C \"\$r\\sub.git\" update-ref refs/heads/main \$h; & \$g -C \$o update-index --cacheinfo \"160000,\$h,sub\"; "
      printf '%s' "& \$g -C \$o commit -q -m 'qa m6x: record sub c2'; $bare& \$g -C \$o remote set-url origin C:/HistqQA/m6-exit/$name/remote.git; " ;;
    pull) printf '%s' "$bare$ahead$origin_local& \$g -C \$o update-ref refs/remotes/origin/qa-gone HEAD; " ;;
    remotes) printf '%s' "$bare" ;;
    remote-writes) printf '%s' "$bare$origin_local& \$g init -q --bare \"\$r\\mirror.git\"; " ;;
    tree) printf '%s' "& \$g -C \$o diff \"--output=\$r\\unmerged.diff\" main...unmerged; " ;;
    am) printf '%s' "& \$g -C \$o format-patch -q \"--output=\$r\\unmerged-2.mbox\" main..unmerged; " ;;
    sync) printf '%s' "$bare$ahead$origin_local& \$g -C \$o checkout -q -- app.txt; " ;;
    *) die "unknown exit prep '$prep'" ;;
  esac
}

# exit_m6_seed <prep> <fixture> <state>: the state folder's seeds, written without a BOM: preferences.json with
# auto-fetch off for every fx-ops run (no fetch racing the probes; the perf runs keep the default, the timer on), and
# profiles.json (QA M6 with the key) where the run's git over ssh uses the tab's profile.
exit_m6_seed() {
  local prep="$1" fixture="$2" state="$3"
  [ "$fixture" = ops ] || return 0
  printf '%s' "New-Item -ItemType Directory -Force $state | Out-Null; "
  printf '%s' "[IO.File]::WriteAllText('$state\\preferences.json', '{\"autoFetchMinutes\":0}'); "
  case "$prep" in
    push | submodule | submodule-moved)
      printf '%s' "[IO.File]::WriteAllText('$state\\profiles.json', '$(exit_m6_profiles)'); " ;;
  esac
}

# The checks exit-m6 does not do: the CI, interactive and VM-side items of the M6 exit list (phase 13's Phase verify).
exit_m6_manual() {
  cat <<'NOTE'
Not checked here (phase 13's Phase verify; record each in its ## Results):
  (1) CI: the roadmap's M6 exit rows green in the MAC chain and on both CI archs (GitOperations remote and
    force-with-lease cases, AutoStash pull, FetchRemotes pruneRemoteBranchIfDeleted / push / pushTag, NetworkTokenTests
    azurePushHookNeverSeesToken, pushHooksNeverSeeToken, lfsStubGetsToken, pushRewriteGetsNoToken,
    fetchRefspecGoesThroughGate, fetchRefspecRefusesInjection, the three pull cases, cloneGate and the push halves of
    the mixed cases, WorktreeOperations, Submodule, PatchFile, PullBranch, PullRequestDiff; fake-transport rows skip on
    Windows with their reason); in the CI test log of x64 and ARM64: G1 PublicPushKeepsTokenFromHook and G2
    WindowsGitTempProbeTests.WrapperHandlesSpacesAndHooksPath passed. G1 over sshd is the push run above.
  (3) Real clicks, after the probe runs and before Cleanup (vm-install stops every running Histq: finish them and close
    the window before any other run). Start the "clicks" ps line printed above in the background (README VM chain
    5b), check focus with vmpal_tree before every click; in this order (the first one needs app.txt still dirty):
      - Settings > General > Notifications > Operation toasts: Errors only; Fetch -> no toast; Checkout of other ->
        Carry Changes (app.txt is dirty) -> the red "Checkout other failed" card with its hint and Copy Error; back to
        All.
      - Sync capsule: Pull > Pull (fast-forward only) -> main at the remote's commit, footer status at once (answer
        Stash & Pull if it asks about app.txt); commit app.txt's change in the WIP panel, then Push -> "Pushed 1 commit
        to origin/main."; Fetch -> toast "Fetch".
      - Remote card "..." > Add Remote... mirror = C:\HistqQA\m6-exit\clicks\mirror.git, then mirror > Push Mirror
        to... -> confirm -> toast, mirror.git holds every ref.
      - Tag pick-stops: Push pick-stops to origin -> the menu then offers Delete pick-stops from origin... -> confirm
        -> gone from origin (git ls-remote --tags origin).
      - Local feature-behind > "Delete feature-behind and origin/feature..." -> Delete Both -> both gone.
      - Worktrees card > Add Worktree... (new branch from main, folder with a space) -> listed, Open in New Tab.
      - Repository > Clone... of ssh://thi@localhost/C:/HistqQA/m6-exit/clonedialog/remote.git (after the clonedialog
        run; sshd running) into a folder with a space, Clone submodules on -> progress, new tab, submodule sub listed.
      - Select the two commits of unmerged > Copy 2 Commits as Patch; Repository > Apply Patch from Clipboard ->
        "Applies cleanly" -> Apply as Commits -> two commits on main -> Undo -> gone (Redo -> back, Undo again).
      - No prompt or credential window at any time (vmpal_tree); close the window (alt+f4); no crash.log in
        C:\HistqQA\state\m6-exit-clicks\Logs.
  (4) Regression: the perf-* runs above are exit-m4's gates with -HistqAutoFetchSeconds 20 (history <= 160 ms, blame
    <= 100 ms, recolour median <= 350 ms); no git process left after the probes (Cleanup's ps line lists any).
  (5) No credential prompt or GCM window during the ssh runs (vmpal_tree); after Cleanup: cmdkey lists no Histq/
    target, no histq-qa-* key in %USERPROFILE%\.ssh, no histq-qa-m6x line in administrators_authorized_keys, no
    localhost line in the real known_hosts (Setup set it aside; Cleanup restores it), no crash.log (each run's crash
    line; Cleanup lists any left); on the Mac: git grep -n "protocol.file.allow" windows/src -> no output.
  (6) du of C:\HistqQA before Setup and after Cleanup recorded; sshd Stopped, StartType Manual (Cleanup's admin line).
NOTE
}

exit_m6_plan() {
  [ $# -le 1 ] || usage
  local dir="${1-$HOME/Downloads/HistqQA-probes/m6-exit}" count index=0
  # The "First:" line's rm -f is run as printed: no empty folder, /, $HOME or a quote that ends its quoting.
  while [ "${dir%/}" != "$dir" ]; do dir="${dir%/}"; done
  case "$dir" in
    "" | "${HOME%/}" | *"'"*)
      echo "qa-data: refused results folder '${1-}': empty, /, \$HOME or holding a single quote (its rm -f line is run as printed)" >&2
      exit 2 ;;
  esac
  local name fixture open probe check prep rest state root args flags flag value names probes
  local du="'{0:N0} bytes' -f (Get-ChildItem C:\\HistqQA -Recurse -Force -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum"
  local ssh="\$s=\"\$env:USERPROFILE\\.ssh\"; "
  local launch="\$f=\"\$env:USERPROFILE\\Downloads\\Histq-win-<RUN>\\<RUN>\"; & \$f\\vm-install.ps1 -Folder \$f -Wait -AppArgs "
  count="$(exit_m6_runs | grep -c .)"
  echo "M6 exit run: $count probe runs in Windows VM 2 on the phase 13 CI build (README.md, VM chain), then:"
  echo "  windows/scripts/qa-data.sh exit-m6 $dir"
  echo "Fixtures (on the Mac): windows/scripts/qa-data.sh fixtures ~/Downloads/HistqQA-data ops and"
  echo "  windows/scripts/qa-data.sh perf-fixtures ~/Downloads/HistqQA-data; copy fx-ops, fx-big-1m, fx-deep-file and"
  echo "  fx-big-file .zip to 'Windows VM 2:C:\\HistqQA\\data'."
  echo "Each run: its \"ps\" line is one PowerShell argument, given as is (no Mac shell quoting) to Windows VM 2's"
  echo "  vmpal_exec: command powershell.exe, args -NoProfile -ExecutionPolicy Bypass -Command <ps>, timeoutSeconds 1800;"
  echo "  replace <RUN> with the CI run id (the build unzipped in Downloads\\Histq-win-<RUN>\\<RUN>, with vm-install.ps1"
  echo "  beside its app folder). It empties the run's root (C:\\HistqQA\\m6-exit\\<name>) and state folder"
  echo "  (C:\\HistqQA\\state\\m6-exit-<name>), unzips a fresh fixture, makes the run's bare remotes, seeds the state"
  echo "  folder, then runs the build and exits with Histq's code (0 expected; an op-run with a planned refused step"
  echo "  exits 0 too). Then its \"fetch\" line, then its \"crash\" line (expect no output). \"admin\" lines go to"
  echo "  vmpal_exec_admin. PowerShell 5 Start-Process splits an argument at spaces: every -AppArgs value is passed as"
  echo "  '\"<value>\"' (an op-run's steps and a folder with a space whole)."
  # Only this plan's own file names are removed, never the folder: a results dir given by mistake loses nothing else;
  # exit-m6 refuses a folder holding any other file (incoming copies land beside it, not in it).
  names=$(exit_m6_expected | tr '\n' ' ')
  probes=$(exit_m6_runs | cut -d'|' -f4 | sort -u | tr '\n' ' ')
  echo "  First: mkdir -p '$dir' '$dir-incoming' && (cd '$dir' && rm -f $names) && (cd '$dir-incoming' && rm -f $probes)"
  echo
  echo "Setup (VM; sshd facts from M5 phase 1 and M6 phase 1: loopback only, Git's bash as DefaultShell, git-receive-pack"
  echo "found there, thi an administrator):"
  echo "  du:    $du"
  echo "  admin: Start-Service sshd; Get-Service sshd | Select-Object Status, StartType"
  printf '  ps:    %s' "$m5_git$ssh"
  # Setup owns the real known_hosts (and known_hosts.old) only through its marker C:\HistqQA\m6-exit\m6x-<name>.state:
  # "saved" (moved to <name>.m6x-saved) or "none" (there was none); Cleanup acts on known_hosts only from it.
  printf '%s' "foreach (\$n in 'known_hosts', 'known_hosts.old') { if ((Test-Path \"C:\\HistqQA\\m6-exit\\m6x-\$n.state\") -or (Test-Path \"\$s\\\$n.m6x-saved\")) { "
  printf '%s' "throw \"C:\\HistqQA\\m6-exit\\m6x-\$n.state or \$s\\\$n.m6x-saved exists: run Cleanup before repeating Setup (a .m6x-saved copy without its marker: move it back to \$n by hand)\" } }; "
  printf '%s' "Remove-Item -Recurse -Force C:\\HistqQA\\m6-exit, C:\\HistqQA\\state\\m6-exit-*, \"\$s\\histq-qa-m6x*\" -ErrorAction SilentlyContinue; "
  printf '%s' "New-Item -ItemType Directory -Force \$s, C:\\HistqQA\\m6-exit | Out-Null; "
  printf '%s' "foreach (\$n in 'known_hosts', 'known_hosts.old') { if (Test-Path \"\$s\\\$n\") { Move-Item -ErrorAction Stop \"\$s\\\$n\" \"\$s\\\$n.m6x-saved\"; \$v='saved' } else { \$v='none' }; "
  printf '%s' "Set-Content -Encoding ascii -ErrorAction Stop \"C:\\HistqQA\\m6-exit\\m6x-\$n.state\" \$v }; "
  printf '%s' "& C:\\Windows\\System32\\OpenSSH\\ssh-keygen.exe -q -t ed25519 -N '\"\"' -C histq-qa-m6x -f \"\$s\\histq-qa-m6x\"; "
  printf '%s' "(& C:\\Windows\\System32\\OpenSSH\\ssh-keyscan.exe localhost 2>\$null) | Set-Content -Encoding ascii -ErrorAction Stop \"\$s\\known_hosts\"; "
  printf '%s' "if (-not (Select-String -Quiet -Path \"\$s\\known_hosts\" -Pattern '^localhost ')) { throw 'ssh-keyscan found no localhost key: is sshd running?' }; "
  printf '%s\n' "if (-not (Test-Path \"\$s\\histq-qa-m6x.pub\")) { throw 'ssh-keygen made no histq-qa-m6x.pub' }; 'setup: key and known_hosts ready'"
  printf '  admin: %s\n' "$(exit_m5_keys_add 'C:\Users\thi\.ssh\histq-qa-m6x.pub')"
  printf '  ps:    %s' "$m5_git"
  printf '%s' "Expand-Archive -Force C:\\HistqQA\\data\\fx-ops.zip C:\\HistqQA\\m6-exit\\setup; "
  printf '%s' "& \$g clone -q --bare C:\\HistqQA\\m6-exit\\setup\\ops\\.git\\origin.git C:\\HistqQA\\m6-exit\\setup\\remote.git; "
  printf '%s\n' "& \$g -c '$m6_ssh_command' ls-remote $m6_ssh/setup/remote.git"
  echo "         (lists HEAD, main and feature over ssh with no prompt, exit 0; if not, stop and fix the setup)"
  printf '  ps:    %s' "$m5_git"
  printf '%s\n' "\$env:GIT_PROTOCOL_FROM_USER='0'; & \$g ls-remote C:/HistqQA/m6-exit/setup/remote.git HEAD 2>&1 | Out-Null; \"git ls-remote over file transport, not from the user: exit \$LASTEXITCODE (expect 128)\"; exit 0"
  echo "         (a refusal line: git's exit code recorded, then exit 0. 128 means the VM's git keeps refusing file"
  echo "         transport for submodules, so op-run-submodules' last submodule-add is refused by git, not by its setup)"
  echo "  (The real known_hosts must hold only Setup's scanned localhost keys during the run: Setup sets known_hosts and"
  echo "  known_hosts.old aside as <name>.m6x-saved and records it in C:\\HistqQA\\m6-exit\\m6x-<name>.state; Cleanup"
  echo "  restores them from that marker only. Setup stops while a marker or a set-aside copy is still there: run Cleanup"
  echo "  first.)"
  while IFS='|' read -r name fixture open probe check prep rest <&3; do
    [ -n "$name" ] || continue
    index=$((index + 1))
    state="C:\\HistqQA\\state\\m6-exit-$name"
    root="C:\\HistqQA\\m6-exit\\$name"
    # vm-install joins -AppArgs with spaces: every probe value is quoted for Histq.exe's own command line.
    args="'-HistqStateDir','$state'"
    [ "$open" = open ] && args="$args,'-HistqOpen','$root\\$fixture'"
    flags="$rest"
    while [ -n "$flags" ]; do
      flag="${flags%%|*}"
      flags="${flags#*|}"
      value="${flags%%|*}"
      if [ "$value" = "$flags" ]; then flags=""; else flags="${flags#*|}"; fi
      args="$args,'$flag','\"$value\"'"
    done
    echo
    echo "[$index/$count] $name  (fx-$fixture.zip, check $check)"
    echo "  needs: $(exit_m6_needs "$name")"
    printf '  ps:    Remove-Item -Recurse -Force %s, %s -ErrorAction SilentlyContinue; %s' "$root" "$state" "$m5_git"
    printf '%s' "\$r='$root'; \$o=\"\$r\\$fixture\"; Expand-Archive -Force C:\\HistqQA\\data\\fx-$fixture.zip \$r; "
    exit_m6_prep "$prep" "$name"
    exit_m6_seed "$prep" "$fixture" "$state"
    printf '%s%s\n' "$launch" "$args"
    printf "  fetch: rm -f '%s/%s.json' '%s-incoming/%s' && \"\$VMPAL\" --cli cp 'Windows VM 2:%s\\\\Probes\\\\%s' '%s-incoming/' && mv '%s-incoming/%s' '%s/%s.json'\n" \
      "$dir" "$name" "$dir" "$probe" "$state" "$probe" "$dir" "$dir" "$probe" "$dir" "$name"
    printf '  crash: "$VMPAL" --cli exec "Windows VM 2" --timeout 1m -- powershell.exe -NoProfile -Command '
    printf '"Get-Content %s\\Logs\\crash.log -ErrorAction SilentlyContinue"\n' "$state"
  done 3< <(exit_m6_runs)
  echo
  echo "Real clicks (item (3) below), after the runs: the \"clicks\" ps line, started in the background (it ends when the"
  echo "  window closes): a fresh fx-ops copy whose origin is a local bare remote one commit ahead, a scratch bare"
  echo "  mirror.git, auto-fetch off and profile QA M6 (its key for the ssh clone)."
  printf '  ps:    Remove-Item -Recurse -Force C:\\HistqQA\\m6-exit\\clicks, C:\\HistqQA\\state\\m6-exit-clicks -ErrorAction SilentlyContinue; %s' "$m5_git"
  printf '%s' "\$r='C:\\HistqQA\\m6-exit\\clicks'; \$o=\"\$r\\ops\"; Expand-Archive -Force C:\\HistqQA\\data\\fx-ops.zip \$r; "
  exit_m6_prep remote-writes clicks
  printf '%s' "\$h=(& \$g -C \"\$r\\remote.git\" -c user.name=QA -c user.email=qa@histq.invalid commit-tree 'main^{tree}' -p main -m 'qa m6x remote commit'); & \$g -C \"\$r\\remote.git\" update-ref refs/heads/main \$h; "
  exit_m6_seed push ops 'C:\HistqQA\state\m6-exit-clicks'
  printf '%s%s\n' "$launch" "'-HistqStateDir','C:\\HistqQA\\state\\m6-exit-clicks','-HistqOpen','C:\\HistqQA\\m6-exit\\clicks\\ops'"
  echo
  echo "Cleanup (VM), after the real clicks:"
  # The admin line first (it reads the .pub file the ps line deletes); sshd is stopped even when it throws.
  printf '  admin: %s' "\$f='$m5_admin_keys'; try { \$d=@(); \$p='C:\\Users\\thi\\.ssh\\histq-qa-m6x.pub'; if (Test-Path \$p) { "
  printf '%s' "$(exit_m5_pub_field "\$p")\$d+=\$b }; "
  exit_m5_keys_drop "(\$d -ccontains \$w[1]) -or (\$w[2] -clike 'histq-qa-m6x*')"
  printf '%s\n' "Remove-Item -Force \"\$f.m5x-bak\" -ErrorAction SilentlyContinue } finally { Stop-Service sshd; Get-Service sshd | Select-Object Status, StartType }"
  printf '  ps:    %s' "$ssh"
  printf '%s' "Get-ChildItem C:\\HistqQA\\state\\m6-exit-*\\Logs\\crash.log -ErrorAction SilentlyContinue | ForEach-Object { \"crash.log left: \$(\$_.FullName)\" }; "
  printf '%s' "Remove-Item -Force \"\$s\\histq-qa-m6x*\" -ErrorAction SilentlyContinue; "
  printf '%s' "foreach (\$n in 'known_hosts', 'known_hosts.old') { \$m=\"C:\\HistqQA\\m6-exit\\m6x-\$n.state\"; \$v=''; if (Test-Path \$m) { \$v=([string](Get-Content -TotalCount 1 \$m)).Trim() }; "
  printf '%s' "if (\$v -eq 'saved' -and (Test-Path \"\$s\\\$n.m6x-saved\")) { Remove-Item -Force \"\$s\\\$n\" -ErrorAction SilentlyContinue; Move-Item -ErrorAction Stop \"\$s\\\$n.m6x-saved\" \"\$s\\\$n\"; Remove-Item \$m } "
  printf '%s' "elseif (\$v -eq 'none') { Remove-Item -Force \"\$s\\\$n\" -ErrorAction SilentlyContinue; Remove-Item \$m } "
  printf '%s' "elseif (Test-Path \"\$s\\\$n.m6x-saved\") { \"note: \$n left as it is (marker '\$v'); \$s\\\$n.m6x-saved is the copy Setup set aside: move it back by hand\" } "
  printf '%s' "elseif (\$v) { \"note: \$n left as it is (marker '\$v', no set-aside copy)\" } else { \"note: no Setup marker for \$n (\$m): \$n left as it is\" } }; "
  printf '%s' "if (Test-Path \"\$s\\known_hosts\") { Select-String -Path \"\$s\\known_hosts\" -Pattern '^(\\[?localhost|\\[?127\\.0\\.0\\.1|\\[?::1)[]:, ]' | ForEach-Object { \"note: the real known_hosts has a loopback line: \$(\$_.Line.Split(' ')[0])\" } }; "
  printf '%s' "Remove-Item -Recurse -Force C:\\HistqQA\\m6-exit, C:\\HistqQA\\state\\m6-exit-*, C:\\HistqQA\\builds\\<RUN>, \"\$env:USERPROFILE\\Downloads\\Histq-win-<RUN>*\" -ErrorAction SilentlyContinue; "
  printf '%s\n' "cmdkey /list | Select-String Histq/; Get-Process Histq, git, ssh, histq-askpass, git-credential-manager -ErrorAction SilentlyContinue; 'clean'"
  echo "         (expect no crash.log, no note on the first run, no cmdkey line and no process, then clean and exit 0;"
  echo "         safe to run again. It removes this run's build and Downloads copies only, and every run's root and"
  echo "         state folder)"
  echo "  du:    $du"
  echo "  Then rm -rf '$dir-incoming' and ~/Downloads/Histq-win/<RUN>* on the Mac."
  echo
  exit_m6_manual
}

# exit_m6_probe <kind> <file> <spec>: the exit-m6 checks done here (clone, clonedialog, submodules, sync, worktree,
# patch and the op-runs' steps). Values come from the VM: printed with control characters blanked, never a secret
# (the probes record lengths, booleans and fingerprints only).
exit_m6_probe() {
  python3 -I - "$@" <<'PY'
import json
import re
import sys

kind, path, spec = sys.argv[1], sys.argv[2], sys.argv[3]
try:
    with open(path, encoding="utf-8-sig") as f:
        probe = json.load(f)
except (OSError, ValueError) as error:
    probe = str(error)
failed = False
checked = 0


def v(value):
    """A VM value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def j(value):
    return v(json.dumps(value))


def check(ok, text):
    global failed, checked
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok
    checked += 1


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool)


SHA = re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$")


def sha(value):
    return isinstance(value, str) and SHA.match(value) is not None


def d(value):
    return value if isinstance(value, dict) else {}


def items(value):
    return [item for item in value if isinstance(item, dict)] if isinstance(value, list) else []


if not isinstance(probe, dict):
    print(f"FAIL  {v(path)} is a JSON object: {j(probe if isinstance(probe, str) else type(probe).__name__)}")
    sys.exit(1)


def check_run(preconditions=True):
    """The planned name, ok with exit 0 and no error, and the probe's own preconditions."""
    check(probe.get("name") == spec, f"the planned name: {j(probe.get('name'))}")
    check(probe.get("ok") is True and probe.get("exit") == 0 and not probe.get("error"),
          f"ok, exit 0, no error: ok {j(probe.get('ok'))}, exit {j(probe.get('exit'))}"
          + (f", error {v(probe.get('error'))} (step {v(probe.get('failedStep'))})" if probe.get("error") else ""))
    if preconditions:
        pre = d(probe.get("preconditions"))
        check(pre.get("ok") is True, f"preconditions ok: {j(pre)}")


def steps_by_id(ids, skippable=()):
    """Each planned step once, with an empty failed list (the probe's own checks); a skipped one is printed."""
    steps = items(probe.get("steps"))
    found = {}
    for step_id in ids:
        matches = [s for s in steps if s.get("id") == step_id]
        check(len(matches) == 1, f"step {step_id} recorded once: {len(matches)}")
        step = matches[0] if len(matches) == 1 else {}
        found[step_id] = step
        if step.get("skipped") is not None:
            word = "WARN" if step_id in skippable else "FAIL"
            print(f"{word}  {step_id} skipped (its checks not run): {v(step.get('skipped'))}")
            if step_id not in skippable:
                check(False, f"{step_id} not skipped")
            continue
        if matches:
            check(step.get("failed") == [], f"{step_id}: the probe's checks passed (failed {j(step.get('failed'))})")
    extra = [s.get("id") for s in steps if s.get("id") not in ids]
    if extra:
        print(f"INFO  other steps: {j(extra)}")
    return found


def frame(step, step_id):
    """The UI rule: the running status in the click's own turn and in the first frame drawn after it."""
    t = d(step.get("timing"))
    print(f"INFO  {step_id}: titleMs {v(t.get('titleMs'))}, spinnerMs {v(t.get('spinnerMs'))}"
          f" (delay {v(t.get('spinnerDelayMs'))})")
    check(t.get("titleAtClick") is True and t.get("runningChangedFrames") == 0 and t.get("titleFrame") == 1,
          f"{step_id}: running status in the click's turn and first frame: titleAtClick {j(t.get('titleAtClick'))},"
          f" runningChangedFrames {j(t.get('runningChangedFrames'))}, titleFrame {j(t.get('titleFrame'))}")


def toasts(step):
    return items(step.get("toasts"))


def only_success(step):
    shown = toasts(step)
    return bool(shown) and all(t.get("kind") == "Success" for t in shown)


# The op-runs: the planned steps in order, each with its expected result ("ok", or "false" for a planned refusal).
def op_steps(refused=()):
    parts = [p.strip() for p in spec.split(";") if p.strip()]
    steps = items(probe.get("steps"))
    if probe.get("error"):
        print(f"FAIL  run error: {v(probe.get('error'))}")
        globals()["failed"] = True
    check(len(steps) == len(parts) and all(s.get("step") == p for s, p in zip(steps, parts)),
          f"the planned steps in order: {len(steps)} of {len(parts)}")
    for s in steps:
        why = s.get("toast") or s.get("message") or ""
        print(f"INFO  step {v(s.get('index'))} '{v(s.get('step'))}': {v(s.get('result'))}"
              + (f", outcome {v(s.get('outcome'))}" if s.get("outcome") else "") + f", {v(s.get('ms'))} ms"
              + (f" ({v(why)})" if why else ""))
        for e in items(s.get("errors")):
            print(f"INFO    error {v(e.get('type'))} {v(e.get('kind'))}: {v(e.get('message'))}")
    for i, (s, p) in enumerate(zip(steps, parts)):
        want = "false" if p in refused else "ok"
        check(s.get("result") == want, f"step {i} '{v(p)}' result {want}: {j(s.get('result'))}")
    return steps if len(steps) == len(parts) else steps + [{}] * (len(parts) - len(steps))


def refs(step, field):
    return {r.get("ref"): r.get("object") for r in items(step.get(field))}


def remote_refs(step, remote, side):
    entry = next((e for e in items(step.get("remoteRefs")) if e.get("remote") == remote), {})
    if entry.get(side + "Error"):
        print(f"INFO  {remote} {side}: {v(entry.get(side + 'Error'))}")
    return {r.get("ref"): r.get("object") for r in items(entry.get(side))} if isinstance(entry.get(side), list) else None


def remotes(step, field):
    return {r.get("name") for r in items(step.get(field))}


def subs(value):
    return {s.get("path"): s for s in items(value)}


if kind.startswith("clone:"):
    check(probe.get("name") == spec, f"the planned name: {j(probe.get('name'))}")
    check(probe.get("ok") is True and probe.get("exit") == 0 and not probe.get("error"),
          f"ok, exit 0, no error: ok {j(probe.get('ok'))}, exit {j(probe.get('exit'))}"
          + (f", error {v(probe.get('error'))} (step {v(probe.get('failedStep'))}, kind {v(probe.get('errorKind'))},"
             f" git exit {v(probe.get('gitExitCode'))})" if probe.get("error") else ""))
    print(f"INFO  url {v(probe.get('url'))}, dest {v(probe.get('dest'))}, profile {v(probe.get('profile'))},"
          f" credentialCount {v(probe.get('credentialCount'))}, {v(probe.get('elapsedMs'))} ms,"
          f" {v(probe.get('progressLines'))} progress lines, last {v(probe.get('lastProgress'))}")
    check(probe.get("cloned") is True and probe.get("headMatches") is True and sha(probe.get("head"))
          and probe.get("head") == probe.get("remoteHead"),
          f"cloned, HEAD the remote's: cloned {j(probe.get('cloned'))}, head {v(probe.get('head'))},"
          f" remoteHead {v(probe.get('remoteHead'))}")
    check(str(probe.get("dest") or "").endswith(" dir"), f"into the folder with a space: {j(probe.get('dest'))}")
    if kind == "clone:ssh":
        check(probe.get("profile") == "sshKey" and str(probe.get("url") or "").startswith("ssh://")
              and "@" not in str(probe.get("url")),
              f"over ssh with the QA key, the URL's user not shown: profile {j(probe.get('profile'))}, url {j(probe.get('url'))}")
    else:
        check(str(probe.get("url") or "").endswith("remote.git") and "://" not in str(probe.get("url")),
              f"from a local path: {j(probe.get('url'))}")
elif kind == "clonedialog":
    check_run(preconditions=False)
    print(f"INFO  url {v(probe.get('url'))}, dest {v(probe.get('dest'))}, profile {v(probe.get('profile'))}")
    s = steps_by_id(["clone", "userinfo", "cancel"], skippable=("cancel",))
    clone, info, cancel = s["clone"], s["userinfo"], s["cancel"]
    print(f"INFO  clone: {v(clone.get('ms'))} ms, {v(clone.get('lineCount'))} lines, loaded {v(clone.get('loadedMs'))} ms")
    sub_list = items(clone.get("submodules"))
    check(clone.get("outcome") == "Cloned" and clone.get("tabOpened") is True and clone.get("headMatchesOrigin") is True,
          f"clone over ssh: outcome {j(clone.get('outcome'))}, tab opened {j(clone.get('tabOpened'))},"
          f" head matches origin {j(clone.get('headMatchesOrigin'))}")
    check(len(sub_list) >= 1 and clone.get("submodulesCheckedOut") is True and clone.get("submoduleWarning") is not True,
          f"with its submodule checked out: {len(sub_list)} submodule(s), checked out"
          f" {j(clone.get('submodulesCheckedOut'))}, warning {j(clone.get('submoduleWarning'))}")
    check(info.get("outcome") == "Failed" and info.get("userinfoShown") is False and info.get("seededShown") is True
          and number(info.get("rawLinesWithUserinfo")) and info.get("rawLinesWithUserinfo") >= 1
          and info.get("shownLinesWithUserinfo") == 0 and info.get("toastUserinfoShown") is False
          and info.get("copyUserinfoShown") is False and info.get("errorTextUserinfoShown") is False,
          f"a failing https://qa:<password>@ clone shows no userinfo: outcome {j(info.get('outcome'))}, raw lines with it"
          f" {j(info.get('rawLinesWithUserinfo'))}, shown {j(info.get('shownLinesWithUserinfo'))}, toast"
          f" {j(info.get('toastUserinfoShown'))}, copy {j(info.get('copyUserinfoShown'))}, error text"
          f" {j(info.get('errorTextUserinfoShown'))}, any {j(info.get('userinfoShown'))}")
    check(info.get("failureToast") is True and info.get("folderLeft") is False,
          f"the failure toast raised and the folder removed: {j(info.get('failureToast'))}, {j(info.get('folderLeft'))}")
    if cancel and cancel.get("skipped") is None:
        check(cancel.get("outcome") == "Stopped" and cancel.get("folderLeft") is False,
              f"cancel: outcome {j(cancel.get('outcome'))}, folder left {j(cancel.get('folderLeft'))}")
elif kind == "submodules":
    check_run()
    pre = d(probe.get("preconditions"))
    print(f"INFO  submodule {v(pre.get('path'))} at {v(pre.get('recorded'))}, detached by the probe"
          f" {v(pre.get('detachedByProbe'))}; made {v(probe.get('submoduleCommit'))} and {v(probe.get('commit'))}")
    s = steps_by_id(["on-forward", "on-back", "off-forward", "off-back"])
    moved, recorded = probe.get("submoduleCommit"), pre.get("recorded")
    for step_id, step in s.items():
        on = step_id.startswith("on-")
        want = moved if step_id == "on-forward" else recorded
        updated = any(t.get("kind") == "Success" and str(t.get("title") or "").startswith("Updated ")
                      for t in toasts(step))
        print(f"INFO  {step_id}: head {v(step.get('headBefore'))} -> {v(step.get('headAfter'))},"
              f" waited {v(step.get('waitedMs'))} ms")
        check(step.get("autoUpdate") is on and sha(want) and step.get("expected") == want
              and step.get("headAfter") == want and step.get("followed") is True,
              f"{step_id}: auto-update {'on' if on else 'off'}, the submodule's HEAD at"
              f" {'the new commit' if step_id == 'on-forward' else 'the recorded commit'}: {j(step.get('headAfter'))}")
        if step_id == "on-forward" or not on:
            check(updated == (step_id == "on-forward"),
                  f"{step_id}: {'the update toast' if on else 'no update with it off'}:"
                  f" {j([t.get('title') for t in toasts(step)])}")
        check(not step.get("errors"), f"{step_id}: no error: {j(step.get('errors'))}")
    check(sha(moved) and moved != recorded, f"the made submodule commit is a new one: {j(moved)}")
    check(probe.get("prefRestored") is True, f"the preference restored: {j(probe.get('prefRestored'))}")
elif kind == "sync":
    check_run()
    s = steps_by_id(["pull", "push", "push-rejected", "fetch", "push-lease", "push-new-branch"])
    pull, push, rejected, fetch, lease, first = (s[i] for i in ("pull", "push", "push-rejected", "fetch", "push-lease",
                                                               "push-new-branch"))
    before, after = d(pull.get("before")), d(pull.get("after"))
    check(sha(before.get("remote")) and before.get("head") != before.get("remote")
          and after.get("head") == before.get("remote") and after.get("tracking") == before.get("remote")
          and any(t.get("kind") == "Success" and t.get("title") == "Pull" for t in toasts(pull)),
          f"pull (fast-forward only): HEAD {v(before.get('head'))} -> {v(after.get('head'))}, the remote's"
          f" {v(before.get('remote'))}, toast {j([t.get('title') for t in toasts(pull)])}")
    made = (push.get("made") or [None])[0]
    check(sha(made) and d(push.get("after")).get("remote") == made and d(push.get("before")).get("remote") != made
          and d(push.get("after")).get("tracking") == made and only_success(push),
          f"push to the local bare remote: the remote at the new commit {v(made)}: {v(d(push.get('after')).get('remote'))}")
    made2 = rejected.get("made") or []
    check(len(made2) >= 2 and d(rejected.get("after")).get("remote") == made2[0]
          and any(e.get("kind") == "GitError.NonFastForward" for e in items(rejected.get("errorKinds")))
          and not rejected.get("prompts")
          and any(t.get("kind") == "Failure" and t.get("detail") for t in toasts(rejected)),
          f"a rejected push: NonFastForward, its hint, no prompt, the remote unchanged:"
          f" {j([e.get('kind') for e in items(rejected.get('errorKinds'))])}")
    check(len(made2) >= 1 and d(fetch.get("after")).get("tracking") == made2[0],
          f"fetch: the tracking ref at the remote's commit: {v(d(fetch.get('after')).get('tracking'))}")
    check(len(made2) >= 2 and len(items(lease.get("prompts"))) == 1 and d(lease.get("after")).get("remote") == made2[1]
          and only_success(lease),
          f"push with lease after the offer: the remote at {v(made2[1] if len(made2) >= 2 else None)}:"
          f" {v(d(lease.get('after')).get('remote'))}")
    check(len(made2) >= 2 and d(first.get("before")).get("remote") is None
          and d(first.get("after")).get("remote") == made2[1] and bool(d(first.get("after")).get("upstream")),
          f"a new branch pushed with its upstream set: {v(d(first.get('after')).get('upstream'))}")
    for step_id in ("pull", "push", "push-rejected", "fetch", "push-lease"):
        frame(s[step_id], step_id)
elif kind == "worktree":
    check_run()
    print(f"INFO  branch {v(probe.get('branch'))}, worktree {v(probe.get('worktreePath'))}")
    s = steps_by_id(["add", "open", "merge", "undo", "remove", "checkout-file"], skippable=("checkout-file",))
    add, opened, merge, undo, remove, checkout = (s[i] for i in ("add", "open", "merge", "undo", "remove",
                                                                  "checkout-file"))
    check(add.get("listed") is True and add.get("folderExists") is True and sha(add.get("expected"))
          and d(add.get("refsAfter")).get("branch") == add.get("expected"),
          f"added: listed {j(add.get('listed'))}, folder {j(add.get('folderExists'))}, branch at main's commit")
    check(opened.get("selectedAtClick") is True and number(opened.get("loadedMs")),
          f"opened in a tab: selected at the click {j(opened.get('selectedAtClick'))}, loaded {v(opened.get('loadedMs'))} ms")
    check(merge.get("outcome") == "Merged" and sha(merge.get("expected"))
          and d(merge.get("refsAfter")).get("branch") == merge.get("expected")
          and d(merge.get("refsBefore")).get("branch") != merge.get("expected") and merge.get("undoEnabled") is True,
          f"merged in the worktree: {j(merge.get('outcome'))}, Undo there {j(merge.get('undoLabel'))}")
    check(sha(undo.get("expected")) and d(undo.get("refsAfter")).get("branch") == undo.get("expected"),
          f"undone in the worktree's tab: the branch back at {v(undo.get('expected'))}")
    check(remove.get("outcome") == "Removed" and remove.get("listed") is False and remove.get("folderExists") is False
          and remove.get("worktreeTabClosed") is True,
          f"removed: {j(remove.get('outcome'))}, listed {j(remove.get('listed'))}, folder {j(remove.get('folderExists'))},"
          f" tab closed {j(remove.get('worktreeTabClosed'))}")
    framed = ["add", "merge", "undo", "remove"]
    if checkout.get("skipped") is None:
        check(checkout.get("fileMatches") is True, f"checkout-file: the file is the commit's: {j(checkout.get('fileMatches'))}")
        framed.append("checkout-file")
    for step_id in framed:
        frame(s[step_id], step_id)
elif kind == "patch":
    check_run()
    pre = d(probe.get("preconditions"))
    ids = ["copy", "save", "reset", "preview", "apply", "undo", "redo", "conflict", "abort"]
    s = steps_by_id(ids)
    apply, undo, redo, conflict, abort = (s[i] for i in ("apply", "undo", "redo", "conflict", "abort"))
    print(f"INFO  copy {v(s['copy'].get('bytes'))} B, save {v(s['save'].get('bytes'))} B, apply {v(apply.get('ms'))} ms")
    check(apply.get("commits") == 2 and apply.get("treeMatches") is True
          and d(apply.get("lastUndo")) == {"kind": "Am", "title": "Apply 2 patches"},
          f"applied as 2 commits, the tree the first HEAD's, journaled Am: {j(apply.get('commits'))},"
          f" {j(apply.get('treeMatches'))}, {j(apply.get('lastUndo'))}")
    check(sha(pre.get("base")) and undo.get("headAfter") == pre.get("base"),
          f"undo: HEAD back at the base {v(pre.get('base'))}: {v(undo.get('headAfter'))}")
    check(sha(apply.get("headAfter")) and redo.get("headAfter") == apply.get("headAfter") and redo.get("treeMatches") is True,
          f"redo: HEAD at the applied commit again: {v(redo.get('headAfter'))}")
    check(conflict.get("operation") == "Am" and str(conflict.get("bannerText") or "").startswith("Applying patch 1/1 onto ")
          and conflict.get("bannerSkip") is True,
          f"a conflicting patch stops with the am banner: {j(conflict.get('operation'))}, {j(conflict.get('bannerText'))}")
    check(abort.get("operation") == "None" and abort.get("bannerShown") is False
          and sha(conflict.get("headBefore")) and abort.get("headAfter") == conflict.get("headBefore"),
          f"abort: HEAD back, no operation, banner gone: {j(abort.get('operation'))}, {j(abort.get('bannerShown'))}")
    for step_id in ("copy", "save", "apply", "undo", "redo", "conflict", "abort"):
        frame(s[step_id], step_id)
elif kind == "oprun-pull":
    st = op_steps()
    refspec, pull, branch, pruned, kept = st[1], st[2], st[4], st[5], st[6]
    remote_main = refs(refspec, "refsAfter").get("refs/heads/qa-refspec")
    check("refs/heads/qa-refspec" not in refs(refspec, "refsBefore") and sha(remote_main),
          f"fetch-refspec: the remote's main fetched into qa-refspec: {v(remote_main)}")
    b, a = refs(pull, "refsBefore"), refs(pull, "refsAfter")
    check(pull.get("outcome") == "Done" and sha(a.get("HEAD")) and a.get("HEAD") != b.get("HEAD")
          and a.get("HEAD") == a.get("refs/heads/main") == a.get("refs/remotes/origin/main") == remote_main,
          f"pull --ff-only: main {v(b.get('refs/heads/main'))} -> {v(a.get('refs/heads/main'))} (the remote's main)")
    b, a = refs(branch, "refsBefore"), refs(branch, "refsAfter")
    check(sha(a.get("refs/heads/feature-behind")) and a.get("refs/heads/feature-behind") != b.get("refs/heads/feature-behind")
          and a.get("refs/heads/feature-behind") == a.get("refs/remotes/origin/feature") and a.get("HEAD") == b.get("HEAD"),
          f"pull-branch feature-behind (not checked out): {v(b.get('refs/heads/feature-behind'))} ->"
          f" {v(a.get('refs/heads/feature-behind'))}, HEAD unchanged")
    check(pruned.get("outcome") == "pruned" and "refs/remotes/origin/qa-gone" in refs(pruned, "refsBefore")
          and "refs/remotes/origin/qa-gone" not in refs(pruned, "refsAfter"),
          f"prune-if-deleted of a branch gone from the remote: {j(pruned.get('outcome'))}")
    check(kept.get("outcome") == "kept" and "refs/remotes/origin/main" in refs(kept, "refsAfter"),
          f"prune-if-deleted of a branch the remote still has: {j(kept.get('outcome'))}")
elif kind == "oprun-remotes":
    bad = [p.strip() for p in spec.split(";") if p.strip().startswith("remote-add -x ")]
    st = op_steps(refused=bad)
    add, rename, url, refused, upstream, remove = st[1:7]
    check("up" not in remotes(add, "remotesBefore") and "up" in remotes(add, "remotesAfter"),
          f"remote-add up: {j(sorted(remotes(add, 'remotesAfter')))}")
    check(remotes(rename, "remotesAfter") >= {"upstream"} and "up" not in remotes(rename, "remotesAfter"),
          f"remote-rename up upstream: {j(sorted(remotes(rename, 'remotesAfter')))}")
    urls = [r.get("url") for r in items(url.get("remotesAfter")) if r.get("name") == "upstream"]
    check(bool(urls) and all(str(u).replace("\\", "/").endswith("op-run-remotes/remote.git") for u in urls)
          and url.get("remotesAfter") != url.get("remotesBefore"),
          f"remote-url upstream: {j(urls)}")
    check(remotes(refused, "remotesAfter") == remotes(refused, "remotesBefore") and bool(refused.get("errors")),
          f"remote-add -x refused before git, remotes unchanged: {j([e.get('kind') for e in items(refused.get('errors'))])}")
    check(upstream.get("upstreamAfter") == "refs/remotes/origin/feature"
          and upstream.get("upstreamBefore") != "refs/remotes/origin/feature",
          f"set-upstream ff-target origin/feature: {j(upstream.get('upstreamBefore'))} -> {j(upstream.get('upstreamAfter'))}")
    check(remotes(remove, "remotesAfter") == {"origin"}, f"remote-remove upstream: {j(sorted(remotes(remove, 'remotesAfter')))}")
elif kind == "oprun-remote-writes":
    st = op_steps()
    mirror, tag, untag, unbranch, rename, both = st[1], st[3], st[4], st[5], st[6], st[7]
    heads = {r: o for r, o in refs(mirror, "refsBefore").items() if str(r).startswith("refs/heads/")}
    after = remote_refs(mirror, "mirror", "after") or {}
    check(remote_refs(mirror, "mirror", "before") == {} and bool(heads)
          and all(after.get(r) == o for r, o in heads.items()),
          f"push-mirror: the empty mirror gets every local branch ({len(heads)}): {len(after)} refs after")
    for name, step, has_before, has_after in (("push-tag", tag, False, True), ("delete-remote-tag", untag, True, False)):
        b, a = remote_refs(step, "origin", "before"), remote_refs(step, "origin", "after")
        check(b is not None and a is not None and ("refs/tags/pick-stops" in b) == has_before
              and ("refs/tags/pick-stops" in a) == has_after,
              f"{name} origin pick-stops: on origin before {j(b is not None and 'refs/tags/pick-stops' in b)},"
              f" after {j(a is not None and 'refs/tags/pick-stops' in a)}")
    for name, step in (("push-mirror", mirror), ("push-tag", tag), ("delete-remote-tag", untag)):
        check(step.get("tagsRelisted") is True and step.get("guardOk") is True,
              f"{name}: the remote's tags listed again, the generation guard kept: {j(step.get('tagsRelisted'))},"
              f" {j(step.get('guardOk'))} (generation {v(step.get('tagsGenerationBefore'))} ->"
              f" {v(step.get('tagsGenerationAfter'))})")
    b, a = remote_refs(unbranch, "mirror", "before") or {}, remote_refs(unbranch, "mirror", "after")
    check("refs/heads/other" in b and a is not None and "refs/heads/other" not in a,
          "delete-remote-branch mirror other: gone from mirror")
    b, a = remote_refs(rename, "mirror", "before") or {}, remote_refs(rename, "mirror", "after") or {}
    check(sha(b.get("refs/heads/unmerged")) and "refs/heads/unmerged" not in a
          and a.get("refs/heads/unmerged-renamed") == b.get("refs/heads/unmerged"),
          "rename-remote-branch mirror unmerged unmerged-renamed: renamed on mirror, same commit")
    b, a = remote_refs(both, "origin", "before") or {}, remote_refs(both, "origin", "after")
    local = refs(both, "refsAfter")
    check("refs/heads/feature" in b and a is not None and "refs/heads/feature" not in a
          and "refs/heads/feature-behind" in refs(both, "refsBefore") and "refs/heads/feature-behind" not in local
          and "refs/remotes/origin/feature" not in local,
          "delete-both feature-behind: the local branch, origin's feature and its tracking ref gone")
elif kind == "oprun-tree":
    st = op_steps()
    add, remove, prune, checkout, apply = st[1:6]
    added = [w for w in items(add.get("worktreesAfter")) if str(w.get("path") or "").endswith("wt one")]
    check(len(items(add.get("worktreesAfter"))) == len(items(add.get("worktreesBefore"))) + 1 and len(added) == 1
          and added[0].get("branch") == "refs/heads/ff-target",
          f"worktree-add ff-target into a folder with a space: {j(added)}")
    check(len(items(remove.get("worktreesAfter"))) == len(items(remove.get("worktreesBefore"))) - 1
          and not [w for w in items(remove.get("worktreesAfter")) if str(w.get("path") or "").endswith("wt one")]
          and remove.get("statusAfter") == remove.get("statusBefore"),
          "worktree-remove: gone, the main worktree's status unchanged")
    check(prune.get("result") == "ok", "worktree-prune ran")
    check(checkout.get("fileMatches") is True,
          f"checkout-file revert-stops revert.txt: blob {v(checkout.get('fileBlob'))}, on disk {v(checkout.get('fileHash'))}")
    check(apply.get("outcome") in ("Applied", "Merged") and apply.get("statusAfter") != apply.get("statusBefore")
          and refs(apply, "refsAfter").get("HEAD") == refs(apply, "refsBefore").get("HEAD"),
          f"apply-patch to the working tree: {j(apply.get('outcome'))}, HEAD unchanged,"
          f" status {len(apply.get('statusBefore') or [])} -> {len(apply.get('statusAfter') or [])} lines")
elif kind == "oprun-am":
    st = op_steps()
    am = st[1]
    last = (items(d(am.get("journal")).get("undo")) or [{}])[-1]
    check(am.get("mails") == 2 and last.get("kind") == "Am"
          and refs(am, "refsAfter").get("HEAD") != refs(am, "refsBefore").get("HEAD"),
          f"am of the 2-mail series: mails {j(am.get('mails'))}, journal {j(last)}")
elif kind == "oprun-submodules":
    bad = [p.strip() for p in spec.split(";") if p.strip().startswith("submodule-add ")]
    st = op_steps(refused=bad)
    listed, update, listed2, remove, add, listed3 = st[0:6]
    first = subs(listed.get("submodules")).get("sub") or {}
    check(first.get("state") == "CheckedOut" and first.get("moved") is True and sha(first.get("recorded")),
          f"submodule-list: sub checked out, behind its recorded commit: {j(first)}")
    before, after = subs(update.get("submodulesBefore")).get("sub") or {}, subs(update.get("submodulesAfter")).get("sub") or {}
    check(before.get("moved") is True and after.get("moved") is False and sha(after.get("head"))
          and after.get("head") == after.get("recorded") and not update.get("submoduleFailures"),
          f"submodule-update sub over ssh: {v(before.get('head'))} -> {v(after.get('head'))}"
          f" (recorded {v(after.get('recorded'))})")
    check((subs(listed2.get("submodules")).get("sub") or {}).get("moved") is False, "submodule-list: sub on its recorded commit")
    gone = [e for e in (remove.get("gitmodulesAfter") or []) + (remove.get("submoduleConfigAfter") or [])
            if str(e).startswith("submodule.sub.")]
    check(remove.get("folderBefore") is True and remove.get("folderAfter") is False
          and remove.get("modulesBefore") is True and remove.get("modulesAfter") is False
          and "sub" not in subs(remove.get("submodulesAfter")) and not gone,
          f"submodule-remove sub: folder {j(remove.get('folderBefore'))} -> {j(remove.get('folderAfter'))},"
          f" .git/modules {j(remove.get('modulesBefore'))} -> {j(remove.get('modulesAfter'))}, entries left {j(gone)}")
    check(bool(add.get("errors")) and add.get("gitmodulesAfter") == add.get("gitmodulesBefore")
          and set(subs(add.get("submodulesAfter"))) == set(subs(add.get("submodulesBefore"))),
          f"submodule-add of ../sub.git (file transport) refused, nothing added:"
          f" {j([e.get('kind') or e.get('type') for e in items(add.get('errors'))])}")
    check(not subs(listed3.get("submodules")), f"submodule-list: none left: {j(sorted(subs(listed3.get('submodules'))))}")
else:
    print(f"FAIL  unknown check '{kind}'")
    failed = True

if checked == 0:
    print("FAIL  nothing checked")
    failed = True
sys.exit(1 if failed else 0)
PY
}

# exit_m6_check <check> <file> <spec>: one run's check (see exit_m6_runs); exits 1 on a FAIL.
exit_m6_check() {
  local check="$1" file="$2" spec="$3"
  case "$check" in
    push) exit_m5_probe name "$file" "$spec" && check_push "$file" ;;
    toasts) exit_m5_probe name "$file" "$spec" && check_toasts "$file" ;;
    clone:* | clonedialog | submodules | sync | worktree | patch) exit_m6_probe "$check" "$file" "$spec" ;;
    oprun-am) exit_m4_probe spec "$file" "$spec" && check_oprun "$file" && exit_m6_probe "$check" "$file" "$spec" ;;
    oprun-*) exit_m4_probe spec "$file" "$spec" && exit_m6_probe "$check" "$file" "$spec" ;;
    tool:*) exit_m4_probe spec "$file" "$spec" && check_tool "$file" "${check#tool:}" ;;
    recolour:*) exit_m4_probe recolour "$file" "$spec" "${check#recolour:}" ;;
    *) die "unknown exit check '$check'" ;;
  esac
}

exit_m6() {
  [ $# -eq 1 ] || usage
  local dir="$1" expected entry base unknown="" passed=0 failures="" total=0
  local name fixture open probe check prep rest spec file out
  [ -d "$dir" ] || { echo "qa-data: no such folder: $dir" >&2; exit 2; }
  # Only this plan's files: a stale or misnamed one is never graded (the M4 lesson), so the folder is refused.
  expected="$(exit_m6_expected | tr '\n' ' ')"
  while IFS= read -r entry; do
    base="${entry##*/}"
    if [ "$base" = .DS_Store ]; then
      echo "WARN  ignored: $base"
    elif [ ! -f "$entry" ] || ! has_word "$base" "$expected"; then
      unknown="$unknown $base"
    fi
  done < <(find "$dir" -mindepth 1 -maxdepth 1)
  if [ -n "$unknown" ]; then
    echo "FAIL  not from exit-m6-plan's list (stale or misnamed, never graded):$unknown"
    echo "exit-m6: FAIL, $dir refused: empty it and copy the run's files again (expected: ${expected% })"
    exit 1
  fi
  while IFS='|' read -r name fixture open probe check prep rest <&3; do
    [ -n "$name" ] || continue
    total=$((total + 1))
    # The first flag's value: the spec the probe's JSON records.
    spec="${rest#*|}"
    spec="${spec%%|*}"
    file="$dir/$name.json"
    echo "== $name ($name.json from fx-$fixture's $probe)"
    if [ ! -f "$file" ]; then
      echo "FAIL  $name: missing $file"
      failures="$failures $name"
      continue
    fi
    # A subshell: a FAIL (exit 1, or die in a checker) ends only this check.
    if out="$( (exit_m6_check "$check" "$file" "$spec") 2>&1)"; then
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "PASS  $name"
      passed=$((passed + 1))
    else
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "FAIL  $name"
      failures="$failures $name"
    fi
  done 3< <(exit_m6_runs)
  echo
  if [ -n "$failures" ]; then
    echo "exit-m6: FAIL, $passed of $total passed; failed:$failures"
  else
    echo "exit-m6: PASS, $passed of $total passed"
  fi
  exit_m6_manual
  [ -z "$failures" ]
}

[ $# -ge 1 ] || usage
command="$1"
shift
case "$command" in
  fixtures) fixtures "$@" ;;
  perf-fixtures) perf_fixtures "$@" ;;
  check-tool) check_tool "$@" ;;
  check-ssh) check_ssh "$@" ;;
  check-oprun) check_oprun "$@" ;;
  remote-ssh) remote_ssh "$@" ;;
  check-fetch) check_fetch "$@" ;;
  check-autofetch) check_autofetch "$@" ;;
  check-hints) check_hints "$@" ;;
  check-trust) check_trust "$@" ;;
  check-push) check_push "$@" ;;
  check-toasts) check_toasts "$@" ;;
  check-rows) check_rows "$@" ;;
  check-scroll) check_scroll "$@" ;;
  dump) dump "$@" ;;
  check) check "$@" ;;
  exit-m4) exit_m4 "$@" ;;
  exit-m4-plan) exit_m4_plan "$@" ;;
  exit-m5) exit_m5 "$@" ;;
  exit-m5-plan) exit_m5_plan "$@" ;;
  exit-m6) exit_m6 "$@" ;;
  exit-m6-plan) exit_m6_plan "$@" ;;
  *) usage ;;
esac
