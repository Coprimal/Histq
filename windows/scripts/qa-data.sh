#!/usr/bin/env bash
# Data and checks for the Windows QA runs (the phase 5 spike, the M2 exit), run on the Mac.
#
# Usage:
#   windows/scripts/qa-data.sh fixtures [out] [name...]
#       Every run also writes [out]/terminal-5mb.txt (M10 gate T1, QaTerminalRun): 65,535 lines of 78 printable ASCII
#       characters and CRLF, then the sentinel line QA-TERMINAL-5MB-SENTINEL-7F3A9C padded with dots to 80 bytes, 5 MiB
#       in all, the same bytes on every run; the name terminal makes only that file. Also (M10 task 3.5, QaTerminalCaseRun)
#       terminal-dsr.txt (the line QA-TERMINAL-REPLAY-MARK-5B21, then ESC[6n), terminal-osc52.txt (an OSC 52 clipboard
#       write, then QA-TERMINAL-OSC52-DONE) and terminal-osc8.txt (OSC 8 links to file:, javascript: and
#       https://example.invalid/ labelled histq-link-file, histq-link-js and histq-link-web, then QA-TERMINAL-OSC8-DONE).
#       With names (graph, big-200k, diff, images, wip, limits, endings, stash, ops, conflicts, avatars, diff-nonascii,
#       submodules; an fx- prefix and a .zip suffix are dropped), builds and zips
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
#       And fx-conflicts.zip (folder conflicts, for the conflict editor's write checks), made the same way, with
#       user.name/user.email and core.autocrlf=false in its own .git/config and the merge tool qa
#       (mergetool.qa.cmd = cp "$REMOTE" "$MERGED": it stages side B, theirs; mergetool.qa.trustExitCode = true;
#       mergetool.keepBackup = false, so no .orig file is left): main merging feature, stopped with MERGE_HEAD on six
#       unmerged paths: lf.txt (a text conflict, LF breaks, two conflicts), crlf.txt (CRLF breaks), image.bin (binary:
#       NUL bytes), deleted.txt (modified on main, deleted on feature: stages 1 and 2), latin1.txt (ISO-8859-1 bytes,
#       not UTF-8) and big.txt (text, every stage over 2 MiB + 1 KiB, so the too large chooser shows). Checked on a copy:
#       the six paths and their stages, and the qa tool staging stage 3 of lf.txt.
#       And fx-avatars.zip (folder avatars, for -HistqAvatarRun stub; M9 task 13.5): a copy of the graph fixture (its
#       folder-tree refs, working tree and index kept as they are) with four empty commits on main, made with
#       commit-tree (the index's staged changes stay staged), fixed dates after the graph's: "Other-author" by
#       other@histq.invalid (the author-filter prep's commit, which the M8 runs made in the VM), "Authored by Copilot"
#       by Copilot's GitHub no-reply address (an agent author), "Four co-authors" (Co-authored-by trailers: Claude
#       <noreply@anthropic.com>, then Ann, Bob and Cy at histq.invalid: two rows and "more:2") and newest "Co-authored
#       by Claude" (one trailer, Claude <noreply@anthropic.com>), both by fixture@histq.invalid. Checked here: the
#       four subjects, authors and trailers, and the same index and working tree as the graph fixture.
#       And fx-diff-nonascii.zip (folder diff-nonascii, for gate D1's -HistqDiffProbe; M11 task 8.4), made as fx-diff
#       (its own HOME, no user or system config, a fixed identity and fixed dates, so its commits are the same on every
#       run): src/Wide.txt, 10,000 lines of CJK (10, 30, 50 or 70 characters by line, so about half of them wrap in a
#       diff card), accented Latin and Vietnamese and an emoji, LF breaks, about 1.5 MB; and src/Other.txt, 3,000
#       lines of ASCII. HEAD rewrites every fifth line of both (2,000 and 600 lines: one hunk each, about 12,000 and
#       3,600 rows). Checked here: the line counts, the numstat, both versions of src/Wide.txt under the 2 MiB diff
#       limit, and the file not ASCII. QaDiffRun's WideFile and OtherFile name these paths (keep in sync).
#       And fx-submodules.zip (folder submodules, for the gitlink change card; M11 task 10.4), hermetic and fixed as
#       fx-diff-nonascii, with its identity and core.autocrlf=false in its own config: main has 3 commits, "Add the
#       submodules fixture", "Add the sub submodule" (sub at lib v1) and "Move sub to lib v3" (sub moved 2 commits); the
#       working tree moves sub 1 more (its checkout on lib v4, unstaged: " M sub"). lib's origin is a bare repo in the
#       fixture's own .git (.git/lib.git) behind relative URLs (./.git/lib.git in .gitmodules and .git/config,
#       ../.git/lib.git as sub's origin), so the unzipped folder needs no fix-up; file transport is allowed only on the
#       build's own add and pulls. Checked here, also on a moved copy: the log, lib's 4 commits, the 2 + 1 moves, the
#       status and submodule status, no protocol.file.allow and no scratch path in the fixture.
#   windows/scripts/qa-data.sh perf-fixtures [out]
#       The perf gates' fixtures (not part of "fixtures"; long: the 1M build takes minutes), each zip skipped when it is
#       already in [out] (default ~/Downloads/HistqQA-data): fx-big-1m.zip (folder big-1m: scripts/make-fixtures.sh
#       --big 1000000 --portable, src/f1.txt changed in every 97th commit, with a commit-graph written as the Mac's
#       big-cg), and from --perf-extra fx-deep-file.zip (folder deep-file: src/Engine.swift, 20,000 lines changed by
#       5,000 commits, renamed from src/OldEngine.swift) and fx-big-file.zip (folder big-file: Sources/Big.swift,
#       2,000,000 bytes). The file history gate runs -HistqToolWalk history:src/f1.txt on big-1m, the blame gate
#       -HistqToolWalk blame:src/Engine.swift on deep-file. Also from --perf-extra (the identity in the repo's own
#       config, core.autocrlf=false added here): fx-big-conflict.zip (folder big-conflict: main merging feature, stopped
#       with MERGE_HEAD on one unmerged path, Sources/Conflict.swift, stages 1/2/3, 200 conflict regions, under
#       2,000,000 bytes) and fx-long-line.zip (folder long-line: data/long.json, one line of 1,000,000 bytes with its
#       newline, one value changed in HEAD, for the diff table's and the blame's 1 MB row). And, made here (hermetic and
#       fixed like fx-stash), fx-long-conflict.zip (folder long-conflict: main merging feature, stopped on long.txt, its
#       one conflict region a 1,000,000-byte line (with its newline) on side A, HEAD's, and a short line on side B;
#       under 2,000,000 bytes). Also (M11 gate P1, the file filter gates of phase 9 and the exit) from --perf-extra
#       fx-many-files.zip (folder many-files: HEAD adds 50,000 small files under pkgNN/modNN/, 50,001 tracked files with
#       README.md), and fx-many-refs.zip (folder many-refs: the Mac's many-refs recipe, make-fixtures.sh --big 50000
#       --many-refs in its own scratch root: 502 local branches (main, topic and 500 feature/bNNNN, 200 of them with an
#       upstream), 5,001 remote refs and 2,000 tags (500 annotated), packed; its origin ../many-refs-origin.git does not
#       exist, so run it with auto-fetch off). Each of these five is checked on an unzipped copy (prints "OK <name>: ..."
#       with its stages, region count, line length and size, file count or ref counts; a failing zip is deleted). An
#       unzipped copy's index holds stale stat data: in the VM run `git update-index -q --refresh` in the fresh copy
#       before any timing.
#   windows/scripts/qa-data.sh check-tool <tool-walk.json> <limitMs>
#       Checks a -HistqToolWalk output: ok, and medianFirstRowsMs <= limitMs (an integer; 160 for the file history
#       gate). Prints each run's firstRowsMs, doneMs, chunksDoneMs (a blame) and rows, then PASS or FAIL; exits 1 on
#       FAIL.
#   windows/scripts/qa-data.sh check-conflict-writes <conflict-run.json> [--chooser <kind>]
#       Grades a -HistqConflictRun output with write steps (save, chunks, take:a|b, keep, delete, mergetool[:<tool>],
#       leave[:save|dont|cancel]) on a fresh fx-conflicts copy: ok, every step ok, at least one write step,
#       placeholderFrame 1, wipSelected equal to the run's path, and each write step graded again from its fields:
#       save, take, keep and mergetool resolved (unmerged false) with indexBlob = expectedBlob; chunks still unmerged
#       on the same stages with worktreeMatches; delete resolved with no indexBlob and no file; leave prompted exactly
#       when dirty, the editor still open only for a dirty Cancel, resolved with indexBlob = expectedBlob after a dirty
#       Save and still unmerged otherwise. With --chooser, the run's chooser (binary, modify-delete, too-large,
#       too-large-deleted; "text" for none) must be that kind. Prints PASS or FAIL per check; exits 1 on any FAIL or
#       missing file, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-rebase <rebase-run.json>
#       Grades a -HistqRebaseRun output (Probes/rebase-run.json). The run's spec is
#       <base>:[order=<i,j,...>;]<action>,<action>,... (no spaces: PowerShell 5 passes it as one argument): the commit
#       <base> names (HEAD~3, a branch, a hash) opens "Interactive Rebase from Here..." through the graph menu's item;
#       order= (optional, then ";") lists the rows' 0-based positions, oldest first, in their new order; then one action
#       per row in that order: pick, reword=<message> ("_" for spaces, no comma or semicolon), squash, fixup, drop, edit.
#       The phase-5 VM check on a fresh fx-ops copy (reorder + reword + squash, then Undo and Redo):
#         -HistqRebaseRun 'HEAD~3:order=1,0,2,3;reword=QA_reworded,pick,pick,squash'
#       (subjects after: "QA reworded", "Change conflict.txt on main", "Change revert.txt to v2"). Checks: ok, no error;
#       skeletonAtOpen and skeletonFrame <= 2 (the sheet's skeleton in the click's call and on the next frames); the
#       rows as arranged are the rows read, in the spec's order with the spec's actions; subjects equal the subjects
#       recomputed here from the spec (pick and edit rows keep theirs, a reword row takes its message, squash, fixup and
#       drop rows add none) and the probe's expectedSubjects; done, outcome Done, no operation in progress; journalTitle
#       "Interactive rebase"; undo and redo done, each restoring its state (undoRestored, redoRestored); the rebase
#       folder removed; no failure or warning toast. Prints INFO lines (times: sheetSkeletonMs, listMs,
#       startToRefreshMs) and PASS or FAIL per check; exits 1 on any FAIL or a missing file, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-activity <activity-log.json> [--secret <text>]... <title>...
#       Grades a -HistqOpenActivityLog output (Probes/activity-log.json, written after the run's other probes: an
#       -HistqOpRun's steps). <title>... are the outcomes the run should have logged, newest first, as the toasts title
#       them (a failure "<title> failed", redacted). The phase-6 VM check on a fresh fx-ops copy:
#         -HistqOpRun "branch-create qa-activity;checkout https://qa:qa-secret@example.invalid/x" -HistqOpenActivityLog YES
#         check-activity activity-log.json --secret qa-secret "Checkout https://example.invalid/x failed" \
#           "Create branch qa-activity"
#       Checks: ok, no error, modalShown; the entries' titles are exactly <title>... in that order; every failure entry
#       has a detail or a message; no entry's title, detail or message holds a URL's userinfo (scheme://user[:pass]@),
#       a token's text (the leak grep's patterns, see leak-grep) or any --secret <text>.
#       Prints INFO lines (rowsAtOpen, the entries) and PASS or FAIL per check; exits 1 on any FAIL or a missing file,
#       2 on bad arguments.
#   windows/scripts/qa-data.sh check-conflict <conflict-run.json> <limitMs>
#       Grades a -HistqConflictRun output (Probes/conflict-run.json; the conflict tick gate: limitMs 6 on big-conflict,
#       an integer): ok, every step ok, at least 10 ticks each with a tickMs, the median tickMs (computed here from the
#       steps) <= limitMs, mismatch 0 (the probe's count and each check it counted, after the load and after every
#       step: a missing one is a FAIL), placeholderFrame 1 (the editor's placeholder in the select's frame) and, for a
#       run that writes output (Output's Win2D rows, since fallback C) or variants (the RichEditBox probes since
#       outputScroll; an older file has neither and is not graded on it), Output's scroll linked and aligned after
#       the load (outputScroll.found and outputScroll.aligned true; missing is a FAIL). Prints each step (tickMs, patch,
#       lines, mismatch, settleMs; an edit@<region>:<text> step's editMs and region, with their median and maximum, as
#       INFO: edit steps are never ticks and are not graded but by ok and mismatch), PASS or FAIL per check, then the
#       median and maximum tickMs, loadMs and longRowMs (measurement only); exits 1 on any FAIL. Older files' INFO
#       fields (variants, splitMs, typedMs, idleSettleMs) are printed when written. A tick that changed nothing is a
#       failed step in the probe, so the steps must each change Output (e.g. never tick a side already ticked); an edit
#       step fails when its region already has the text.
#   windows/scripts/qa-data.sh check-longline <long-line.json> <conflict-run.json> <limitMs>
#       Grades the 1 MB line gate (limitMs 12): the -HistqLongLineRun output on fx-long-line (ok; diffRowMs and
#       blameRowMs each <= limitMs, each row the 1 MB line, length >= 999,999 UTF-16 units, drawn cut with the
#       LongLine mark) and a -HistqConflictRun output on fx-long-conflict (ok; longRowMs.a <= limitMs, the same length
#       and cut on longRowLength.a and longRowCut.a). A missing number or one that is not a number is a FAIL. Prints
#       PASS or FAIL per check (INFO: the diff mode and wrap, pane B's and Output's draws, an older file's Output note);
#       exits 1 on any FAIL.
#   windows/scripts/qa-data.sh check-ssh <ssh.json> [<ssh-connect.json>]
#       Checks a -HistqSshProbe output: ok, ssh, ssh-keygen and ssh-keyscan resolved to Windows' own OpenSSH
#       (System32\OpenSSH) and GIT_SSH_COMMAND running that ssh, the histq-qa key generated with an ed25519 public key
#       line, its access list owner-only (inheritance off, only the current user), a second generate refused with
#       KeyExists, at least one scanned host key line, trusted into the probe's known_hosts, and the scan's trust into
#       the copy with a bogus changed key refused with KeyChanged and that copy unchanged. With the
#       -HistqSshProbeConnect output too (same name): ok and ssh's exit code 0. Prints PASS or FAIL per check (INFO: the
#       public key, fingerprints, ssh's stderr tail); exits 1 on any FAIL.
#   windows/scripts/qa-data.sh check-oprun <op-run.json> [--selection]
#       Checks a -HistqOpRun output's undo and redo of each op. Its steps must start with "state", then each op
#       (commit, amend, edit-message, stage <path>, unstage <path>, discard <path>, stash-save, stash-apply, stash-pop,
#       stash-drop, checkout <ref> [as <local>] [stash|carry], branch-create <name> [<from>] [checkout],
#       branch-rename <old> <new>, branch-delete <name> [force], tag-create <name> [<at> [message...]],
#       tag-delete <name>, reset <soft|mixed|hard> <rev>, merge <rev> [ff|ff-only|no-ff], rebase <upstream> [stash],
#       pick <rev> [<mainline>], revert <rev> [<mainline>], continue, skip, resolve <path> <ours|theirs>,
#       rebase-i <commit> [order=<i,j,...>] <action,action,...>) followed by "state;undo;state;redo;state";
#       rebase-i is Interactive Rebase from Here on <commit> (journaled as a rebase): its rows are <commit> and every
#       commit after it on the first-parent line, oldest first; order=, the optional second word, lists the rows'
#       0-based positions (oldest first) in their new order (order=1,0 swaps two rows); then one action per row in that
#       new order: pick, reword=<subject> (the new message, _ for spaces, no comma), squash, fixup, drop or edit. A
#       squash group (a kept row and the squash rows after it) takes the default squash message (every message, the kept
#       row's first, fixups left out, joined by a blank line), as there is no message input. A count that does not fit
#       the rows fails the run; a refusal (a merge in the range, an operation in progress) or a conflict is "false" with
#       its message; "outcome" is Done or AutostashPending (git holds the local changes until the stop ends: "false"
#       too). merge-tool <path> [<tool>] (git's mergetool on one conflicted path, the tool from git's config without a
#       name) is not journaled, like ff and abort;
#       the state before an op is the state step before it (the last group's final state). For each op: its three
#       steps "ok", the op changed the state, the state after its undo equals the state before it, and the state after
#       its redo equals the state after it: HEAD and the branch it points to (headRef), the index tree (an index with
#       conflicts fails), the operation in progress, the worktree hashes, refs/heads and refs/tags exactly (created,
#       renamed and deleted ones too) with each branch's upstream (an output without headRef, operation or upstream
#       compares them as none); the stash list as a set of hashes, and refs/stash unless the stash a stash step took
#       was not the newest (undoing a drop or a pop stores it again on top, as on the Mac). Outside a group: a merge,
#       rebase, rebase-i (also at an edit row), pick, revert, continue or skip that stops (its next "state" has an
#       operation in progress) has no undo pair of its own and prints STOP (read its toast, operation and conflicted
#       paths in the json); the continue or skip group that completes it is checked against the state before the stopped
#       op (undo takes the whole operation back), and "abort;state" after it must restore that state (PASS or FAIL). A
#       resolve is journaled while an operation is stopped (both sides have the file): its group needs that operation
#       and the path's stages 2 and 3 in the state before it and the path no longer conflicted after it; the state after
#       its undo equals the one before on all of the above plus the conflicted paths and the unmerged stages (ls-files
#       -u: path, stage, mode, blob) exactly, without the missing index tree and without the resolved file's worktree
#       hash (checkout -m writes its markers labelled ours/theirs, not HEAD/<branch>); the state after its redo equals
#       the one after it the same way, the file's hash too. A resolve outside a group there (followed by continue or
#       skip, which drop it: undo then takes the whole operation back) prints INFO. A step that is false and changes
#       nothing (next "state" equal to the one before; a conflicted index aside) is a PASS refusal (a diverged ff or
#       ff-only merge, a rebase over a dirty tree, a continue with conflicted paths left). ff and abort are not
#       journaled: never put them in a group (an undo there undoes the op before); a successful ff prints INFO. A
#       merge-tool that is "ok" with a "state" after it is a PASS when its path, conflicted in the state before it, is
#       no longer conflicted there (staged: no unmerged stage left), naming the side the file now equals (ours, theirs,
#       or neither, from the stages in the state before it); during a stop it counts as a checked resolve. Prints
#       PASS or FAIL per op (a continue, abort or skip with no stop before it, any other step outside a group, a stop
#       left open without a checked resolve group, or nothing checked is a FAIL; a stop left open after one prints
#       INFO); exits 1 on any FAIL. op-run.json's own "ok" is false whenever a step is false (an expected
#       stop or refusal too): this check is the verdict. E.g.
#       "state;commit;state;undo;state;redo;state;stage src/app.txt;state;undo;state;redo;state", or on fx-ops
#       "state;merge conflict;state;continue;state;resolve conflict.txt theirs;continue;state;undo;state;redo;state",
#       "state;merge conflict;state;resolve conflict.txt theirs;state;undo;state;redo;state" (the resolve's own undo)
#       and "state;merge conflict;state;abort;state"; on a fresh fx-ops copy
#       "state;rebase-i HEAD~2 pick,squash,reword=qa_reword;state;undo;state;redo;state" (HEAD~2 with HEAD~1 squashed
#       into it, then HEAD reworded "qa reword") and
#       "state;rebase-i HEAD~2 order=1,0,2 pick,pick,pick;state;undo;state;redo;state" (its two oldest rows swapped:
#       they change other files); on a second fresh fx-ops copy whose .git/config sets the fake merge tool "qa"
#       "state;merge conflict;state;merge-tool conflict.txt qa;state" (STOP, then PASS with conflict.txt = theirs; git
#       leaves conflict.txt.orig, untracked, in the worktree hashes). Set that tool by writing the copy's .git/config,
#       never with git config on a PowerShell line: PowerShell 5 does not escape the double quotes inside an argument it
#       passes to a native exe, so git gets the value cut into other words. In a .ps1 file ($repo the copy's folder):
#         [IO.File]::AppendAllText("$repo\.git\config", ('[mergetool "qa"]', '  cmd = cp \"$REMOTE\" \"$MERGED\"',
#           '  trustExitCode = true', '') -join "`n")
#       (single quotes keep $REMOTE and \" as they are); git config --get mergetool.qa.cmd then prints
#       cp "$REMOTE" "$MERGED".
#       The selection (M7 phase 6, the Mac's dropVanishedSelection): every "state" that recorded one ("selected",
#       "dirty", "wipRow", "selectionSettled"; "dirty" is git's status --porcelain) is checked against the one before:
#       after wip selected, HEAD's id once the tree is clean (a commit, a stash save, a discard), wip or HEAD's id while
#       it is dirty (an autostash may clean and dirty it within the step); after a stash selected, that stash while it is
#       listed, else HEAD's id (the Mac moves a dropped or popped stash to HEAD, not to the WIP row its pop makes); after
#       any other row, never "none" while HEAD exists; the first state is never "none" while HEAD exists. A state that
#       did not settle (the graph showed git's HEAD and WIP row within 10 s) prints INFO. One PASS, FAIL or INFO per
#       state. With --selection (a fresh copy, every step through the tab): the first state must be the default row
#       (wip when dirty, else HEAD's id), a state that did not settle is a FAIL, an op that is "ok" but not followed by
#       an undo group prints INFO instead of FAIL (only the selection of the states around it is checked), and at
#       least one state must have recorded a selection. The phase-6 VM checks,
#       each on a fresh fx-ops copy (app.txt the only change):
#         "state;stage app.txt;commit;state" (wip, then HEAD's id: check-oprun --selection), and
#         "state;stash-save;state;stash-pop;state" (wip, then HEAD's id after the save, HEAD's id kept after the pop:
#         check-oprun --selection).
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
#   windows/scripts/qa-data.sh check-signin <signin.json>
#       Grades a -HistqSignInRun github output (Probes/signin.json; M8 phase 6: Settings > Integrations > Add Account >
#       GitHub on the stub, then Disconnect, with a fresh random profile id). Checks: not refused (a hosting stub flag
#       and -HistqStateDir on); ok and exit 0; the probe's id not the persistent profile's; none of its targets before;
#       userCodeShown, openRecorded, signedIn, tokenReadable, tokenIsStubToken, ownTargetListed and paneTokenStored
#       true; disconnectError false; its own targets gone (ownTargetsAfter 0, ownTokenAfter and ownOAuthAfter false);
#       the persistent target untouched (persistentPresentBefore and persistentPresentAfter recorded, present after when
#       present before, persistentUnchanged true); cleanupDeleted 0 and no cleanupWin32Error (left out when null); the
#       stub answered (requests.answered > 0) and requests.nonStub, bypassed, refused and foreignToken 0; browserLaunched,
#       avatarRequests and webViewRequests 0; no leak-grep pattern anywhere in the file. A missing field is a FAIL.
#       Prints PASS or FAIL per check (values only as booleans, numbers or a type name) and INFO lines (steps with their
#       ms, request counts, routes, recorded links by host; free text withheld when the file holds a leak); FAIL when
#       the file is not a JSON object; exits 1 on any FAIL, 2 on bad arguments.
#       kind "gitlab" (-HistqSignInRun gitlab -HistqGitHubStub YES -HistqHostingStubKind gitlab; M8 task 12.3: Add
#       Account > GitLab on gitlab.com): the same checks with gitlab.com's names (Open gitlab.com/oauth/device, its
#       gitlab.com target), plus: every answered route on gitlab.com; the device flow on the stub (POST
#       gitlab.com/oauth/authorize_device at least once, POST gitlab.com/oauth/token at least twice: the pending poll and
#       the token) and GET gitlab.com/api/v4/user at least twice (the dialog's and the pane's checks); the only recorded
#       link https://gitlab.com/oauth/device (no code in it). Without that kind (github or missing) the output is as
#       before.
#       kind "azure" (-HistqSignInRun azure -HistqGitHubStub YES -HistqHostingStubKind azure; M8 task 16.3: Add Account >
#       Azure DevOps, Sign in with Microsoft through the loopback on the stub): the same checks with dev.azure.com's
#       names but no device code (userCodeShown and openRecorded are not graded), plus: every answered route on
#       dev.azure.com or app.vssps.visualstudio.com, login.microsoftonline.com only for POST
#       /organizations/oauth2/v2.0/token; that token route exactly twice (the code exchange and the probe's one
#       renewal), GET app.vssps.visualstudio.com/_apis/profile/profiles/me at least twice (the dialog's and the pane's
#       checks) and GET .../_apis/accounts at least once (the pane's organizations); authorizeRecorded true and every
#       authorize boolean (endpoint, clientId, responseCode, loopbackRedirect, state, s256Challenge, scopes) true with
#       callbackStatus 200 (the stub's raw GET to the listener on 127.0.0.1 answered); the only recorded link
#       https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize, without its query; tokenBytes over 2560
#       and tokenRecords at least 2 (the token stored in #n parts, seen by name); oauthRecord, oauthRefresh true and
#       oauthRecords at least 1; organizations 1; renewed, refreshRotated and tokenAfterRenewIsStubToken true;
#       ownRecordsAfter 0 (no record of the probe id left, parts included).
#   windows/scripts/qa-data.sh check-ai <probe-dir> [--typed <query>] [--setting <id>]
#       Grades a -HistqAI test|load-models|save-key run (M9 gate V1; QaAIRun in windows/src/Histq.App/Debug/QaAIRun.cs):
#       <probe-dir> holds ai.json (or Probes/ai.json) and ai.log as copied from the state dir, and the stub's request
#       captures as its ai-bodies folder (the state dir's ai-bodies\) or an ai-bodies.zip of it (read in memory, never
#       extracted); without either the bodies are not scanned (an INFO line says so, no FAIL). Checks, for every run:
#       ai.json a JSON object with its requests counts; requests.nonStub and requests.hosting 0 (no AI request outside
#       the stub, no HostingHttp request); no leak-grep pattern (the AI key shapes and the stub's fake key included) in
#       ai.json, ai.log or any captured body. A run without the stub (stubMode missing: no -HistqAIStub, another value, or no
#       -HistqStateDir) must be refused: refused true, outcome "refused", a refusal text, exit 2, and requests.ai and
#       stubAnswered 0; a stub run is refused only for save-key without -HistqKeychain memory (memoryKeychain false).
#       A stub run (stubMode "YES" or "error", not refused): ok true, exit 0, stateDirMode and memoryKeychain true,
#       requests.stubAnswered > 0 and requests.ai equal to it, runningAtClick true (the click's state set in its own
#       call), clickToFrameMs a number, the steps "settings" and the hook's own, ai.log's "click <hook>" and "stub
#       request" lines, and per hook:
#       test (YES): outcome "ok", testText "<provider> answered with <model>.", ai.log "test-connection ok <provider>
#       pieces <n>" (n >= 1). test (error): outcome "failed", errorText holding 401 (the stub's 401 text), ai.log
#       "test-connection failed".
#       load-models (YES): outcome "loaded", ids exactly stub-model-a and stub-model-b (AIModelList strips the stub's
#       "models/"), the filter "b" keeps both with stub-model-b first and "model-b" keeps stub-model-b alone,
#       pickerShown true and pickerTitle "2 models", ai.log "models loaded <provider> 2: stub-model-a,stub-model-b";
#       --typed <query>: typedFilters holds that query keeping stub-model-b (the filter typed in the VM by vmpal_act),
#       with the same ids as the probe's own filter on it when the query is b or model-b.
#       load-models (error): outcome "failed", errorText holding 401.
#       save-key (YES): outcome "saved", keyStoredBeforeSave false and keyGoneBeforeSave true (the memory store read
#       after the remove), keyFieldClearedAtClick true, keyStoredAfter and keyIsFakeKey true (the store read after
#       Save), ai.log "key saved <provider>" after a "list models" line (the key checked first).
#       save-key (error): outcome "notSaved", errorText holding 401, keyGoneBeforeSave true, keyStoredAfter false,
#       ai.log "key not saved".
#       The result card's hooks (M9 task 9.6, QaAICardRun; generate, improve-message, squash-message, pr-describe with
#       apply, amend, cancel, regenerate, close-tab or close-window) are graded on their own: requests.nonStub 0, and
#       requests.hosting 0 but for pr-describe on the GitHub stub (gitHubStub true), where every HostingHttp request
#       reached the stub instead (hostingStub.nonStub 0, hostingStub.observed equal to requests.hosting); refused
#       without the stub, or pr-describe without -HistqGitHubStub YES (gitHubStub false), as above (and no card);
#       otherwise ok true, exit 0, the hook's target (commit-box, reword-row, squash, pull-request), stateDirMode and
#       memoryKeychain true, no failedStep, clicked true with a card, every card the hook's job (commit-message,
#       improve-message, squash-message, pull-request), ai.log "click <hook>", the first card's skeletonAtShown true.
#       close-tab / close-window: action (option, done, cardClosed, phase "preparing"), ai.log "<option> <logName> phase
#       preparing", requests.ai and stubAnswered 0 and no "stub request" line (close-window: windowClosed true). Every
#       other run: the stub answered every AI request (stubAnswered > 0, equal to ai) with "stub request" lines;
#       skeletonFrame 1 or 2 with skeletonAtFrame true and clickToFrameMs (the click's frame); firstWordsMs and
#       firstWordsLength > 0. cancel: action cancel done with cardClosed, the card "cancelled", ai.log "cancel <logName>
#       after reply chars <n>" (n > 0). Else every card "finished" with one "finished <logName> chars <n> first-line"
#       line each; regenerate: regenerated true, 2 cards or more, ai.log "regenerate", stubAnswered >= 2;
#       generate,amend: ai.log "amend on"; apply: applied.done, landed and cardClosed true, applied.formOpen true over
#       the rebase sheet or the Create form (false for the commit box), the target's text as Apply splits the answer
#       (summaryMatches and descriptionMatches with summaryLength > 0 and descriptionLength > 0 unless summaryOnly;
#       reword-row: rowIsReword, messageMatches, messageLength > 0; generate: applied.amend as asked), ai.log "apply
#       <logName> error none card-open false", "form-open <logName> <true|false>" and for the commit box
#       "commit-box summary ...".
#       The conflict editor's hooks (M9 task 10.4, QaAIConflictRun; resolve, resolve-all, explain-conflict on the
#       -HistqConflictRun conflict, with apply, undo, close-tab, close-window or excluded) are graded on their own:
#       requests.nonStub and requests.hosting 0; refused without the stub or without -HistqConflictRun
#       (conflictRunGiven false; another refusal is a FAIL); otherwise ok true, exit 0, target "conflict", stateDirMode and
#       memoryKeychain true, no failedStep, conflictRunGiven, conflictOpened and utf8 true with regions > 0 and
#       0 < unresolvedAtOpen <= regions, excluded matching the option. excluded: aiIgnore "excluded"; the three buttons
#       (explain-conflict, resolve, resolve-all) shown, not enabled, reason "This file is excluded by .aiignore"; clicked
#       false and no "click <hook>"; ai.log "unavailable <hook>: This file is excluded by .aiignore" and "bypass <hook>"
#       (bypassed true); requests.ai and stubAnswered 0 and no "stub request" line; resolve: the card failed with that
#       error and ai.log "failed resolution: ..."; resolve-all: the batch finished with ok 0 and failed = targets > 0,
#       every region failed with it, ai.log "batch finished ok=0 failed=<targets>"; explain-conflict: every chat turn
#       failed with it, ai.log "chat failed ai explain-conflict: ..."; unchanged and diskUnchanged true. Every other run:
#       aiIgnore "allowed", clicked true with "click <hook>", no "bypass" line. close-tab / close-window: ai.log
#       "<option> resolution phase preparing" (resolve), exactly one "<option> resolve-all started <n> of <m>" with m =
#       unresolvedAtOpen and n <= m (resolve-all) or "<option> chat explain-conflict generating true" (explain-conflict);
#       action option, done and closed true; requests.ai and stubAnswered 0 and no "stub request" line (close-window:
#       windowClosed true). Else the stub answered every request (stubAnswered > 0, equal to ai, "stub request" lines),
#       and resolve: the card finished with answerIsSides (side A then side B, LF breaks) and reasonLength > 0, one
#       "finished resolution chars <n> first-line "..." reason "..."" line, stubAnswered 1; apply: applied done, landed,
#       cardClosed and outputMatches true, regions = sessionRegions = changedRegions (one region), sessionRefused false,
#       unresolvedBefore = unresolvedAtOpen and unresolvedAfter one less, dirty and diskUnchanged true, ai.log "apply
#       resolution error none card-open false", "form-open resolution false" and one "resolution conflict <k> region <r>
#       manual-regions [...] changed-regions [<r>] unresolved <a>-><a - 1> line-break ... output ..." line. resolve-all:
#       batch.targets = unresolvedAtOpen (a region record each), finished with ok = targets and failed 0, every region
#       finished with answerIsSides and reasonLength > 0, ai.log "batch finished ok=<targets> failed=0", stubAnswered =
#       targets; apply: applied done, landed, cardClosed, outputMatches, regions = every region record's (sorted) =
#       sessionRegions, sessionRefused false, unresolvedBefore = unresolvedAtOpen, unresolvedAfter 0, ai.log "apply-batch
#       regions [<r>, <r>] error none"; undo: undone available, done, backToStart and outputRestored true, unresolved
#       0 -> unresolvedAtOpen (also sessionBefore / sessionAfter), ai.log "unresolved 0-><unresolvedAtOpen>" and no
#       "undo unavailable"; diskUnchanged true. explain-conflict: chat opened and started, the first turn
#       "explain-conflict" finished with replyLength > 0, ai.log "chat finished ai explain-conflict chars <n>" (n > 0),
#       unchanged and diskUnchanged true.
#       Catch Up and Ask AI on a failure toast (M9 task 11.4, QaAIChatHookRun; catch-up with escape or none,
#       catch-up-selection, ask-ai with typed or none) are graded on their own: requests.nonStub and requests.hosting 0;
#       refused without the stub (another refusal is a FAIL); otherwise ok true, exit 0, the target (catch-up, selection,
#       toast), stateDirMode and memoryKeychain true, no failedStep, no option but catch-up's escape and ask-ai's typed. catch-up,escape: catchUp.shown,
#       sheetClosed and cardGone true; action escape, done and buildingAtEscape true; ai.log "escape catch-up building
#       true"; clicked false, no "click catch-up", no "catch-up commits=" line, no catchUp.sent, no "summarize" action; no
#       chat turn; requests.ai and stubAnswered 0 and no "stub request" line. Every other run: clicked true with "click
#       <hook>"; the stub answered every request (stubAnswered > 0, equal to ai, "stub request" lines); the chat opened
#       and its first turn (logName catch-up, or ask-ai) finished with replyLength > 0, ai.log "chat finished ai
#       <logName> chars <n>" (n > 0). catch-up / catch-up-selection: catchUp.shown and includesHead true with candidates
#       3 (catch-up: fromRow 3 and ai.log "open catch-up above row 3") or 2 (catch-up-selection: selected 2); builds >= 1,
#       buildErrors 0; exactly one ai.log "catch-up commits=<n> bytes=<b> tokens=<t>" (the Mac's line) with n the
#       candidates and n, b, t equal to catchUp.ready (b, t > 0); catchUp.sent equal to ready; the action "summarize",
#       sheetClosed and cardGone true. ask-ai (the commit from the commit box; typed: text typed into the box while it
#       runs): askAI.failuresBefore 0 and seamTakenBeforeCommit false (the commit's toast is the run's first failure),
#       askAI.typed true with typed and false without, commitOk false and ai.log "commit ok false"; the box: without
#       typed putBack true, typedKept false and ai.log "box put-back true" (the message back in the empty box), with typed
#       putBack false, typedKept true, ai.log "typed while the commit ran" and "box put-back false"; firstFailure
#       titleIsCommitFailed and hasAskAI true, messageRedacted true, messageTokenShape and messageUserInfo false,
#       messageLength > 0; the commit's message goes with Ask AI only when it was not put back (WIPPanel.swift
#       1004-1032 at ee39bcc): firstFailure.commitMessage and clicked.commitMessage false without typed, true with it;
#       clicked titleLength 6 ("Commit"), afterCommit and sameSession true, ai.log "ask-ai clicked title-length 6
#       commit-message false" (typed: "... commit-message true").
#       A chat setting card (M9 task 12.4, QaAISettingCardRun: -HistqAIChatAsk with -HistqAIChatCard apply|cancel|show
#       and one propose_setting_change call in -HistqAIStubTool; hook "setting-card") is graded on its own against
#       --setting <id>, the catalog row the run proposed (required: a setting card run without it, or --setting with
#       another run, is a FAIL; an id the catalog copy here does not hold too): requests.nonStub and requests.hosting 0;
#       refused only without the stub; otherwise ok true, exit 0, the target chat, stateDirMode and memoryKeychain true,
#       no failedStep, options exactly one of apply, cancel, show; the stub answered every request ("stub request"
#       lines), ai.log "chat-ask" and exactly one "stub tool-call propose_setting_change" (no git tool), the chat opened
#       and its turn "chat-send" finished with replyLength > 0 (ai.log "chat finished ai chat-send chars <n>", n > 0);
#       settingEntries 1, proposal.id the --setting id, proposal.tool propose_setting_change and proposal.paneId the
#       row's page (the catalog copy: general, ai, terminal, profiles, ssh, integrations); a changeable row: locked
#       false, state "proposed", a catalog value and ai.log "setting proposed <id> <value>" once; a locked row: locked true, state
#       "shown", value "?" and no "setting proposed" line; clicked true, action.option the action and action.done true;
#       values.before and values.after (every changeable row's value read from preferences.json) non-empty. apply on a
#       changeable row: applied.id the row, applied.new the proposal's value, applied.old its value before (and not the
#       new one), applied.landed true with reread and values.after equal to the new value, values.changed exactly [id],
#       values.keysChanged exactly the row's preference key, catalogWrites >= 1, stateAfter "applied", ai.log "setting applied <id> <old>-><new>" once, no refusal or
#       cancel. apply on a locked row: applyRefused.id the row with reason "locked", nothing applied, ai.log "setting
#       apply refused <id>" once and no "setting applied", stateAfter "shown". cancel (a changeable row only):
#       cancelled.id the row, nothing applied or refused, stateAfter "cancelled", ai.log "setting cancelled <id>" once.
#       show: revealPath the proposal's path and ai.log "setting reveal <path>" once; reveal (SettingsWindow's
#       QaRevealed) on the row's page with paneShown true, at level "row" with rowId the id and flashed true for a row,
#       or (profiles, ssh, integrations) level "pane" with no rowId and flashed false; stateAfter the proposal's state;
#       nothing applied, refused or cancelled. Every action but apply on a changeable row: nothing written
#       (values.changed and values.keysChanged empty, catalogWrites 0; a missing applied, applyRefused or cancelled is
#       none). The writes after the action (writesAfterAction, writtenKeys) are INFO only. Ids are printed only when
#       they are catalog-id shaped, values never.
#       A pull request AI run (M11 task 13.1, QaAIPrRun: -HistqAI pr-resolve-ai|pr-explain with -HistqAIStub YES,
#       -HistqKeychain memory, -HistqGitHubStub YES and, for pr-resolve-ai, -HistqPRMergeable false on pr-stub-repo's
#       fixture made with -Conflict -Canary; the exact launch lines are in pr-stub-repo's header) is graded on its own:
#       requests.nonStub 0 and every HostingHttp request observed by the GitHub stub (hostingStub.nonStub 0, observed =
#       requests.hosting); refused only without the stub, the state dir, the GitHub stub or the memory key store;
#       otherwise ok true, exit 0, target pull-request-ai, stateDirMode, memoryKeychain and gitHubStub true, no
#       failedStep, prOpened and clicked true, ai.log "click <hook>", the AI stub answered every request (stubAnswered >
#       0, equal to ai). pr-resolve-ai: conflicts true, resolve.outcome "resolve pr 1 ai stopped <n>" (n > 0, also in
#       ai.log), resolve.onHead and mergeInProgress true, conflicted 3 (gone.txt, long.txt, private/x.txt), openedPath
#       long.txt and openedBothSides true (the first UU or AA conflict; private/x.txt, excluded by .aiignore, sorts after
#       it), batch.shown and autoStarted true, batch.ok = regions >= 1 and failed 0, applied false and
#       fileUnchanged true (nothing written without the user's Apply). pr-explain: menu exactly "Explain", "Add to AI
#       Chat", both enabled; explained true; chat.outcome "finished" with replyLength > 0; applied false or missing.
#         windows/scripts/qa-data.sh check-ai ~/Downloads/HistqQA-probes/m11/m11-13-pr-resolve-ai
#         windows/scripts/qa-data.sh check-ai ~/Downloads/HistqQA-probes/m11/m11-13-pr-explain
#       (then check-ai-canary <probe-dir> ~/Downloads/HistqQA-probes/m9/canary.txt on each).
#       A missing field is a FAIL. Prints PASS or FAIL per check (values only as booleans, numbers or a type name) and
#       INFO lines (hook, stub mode, outcome, provider, model, steps, counts; free text withheld when a file holds a
#       leak); exits 1 on any FAIL, 2 on bad arguments.
#   windows/scripts/qa-data.sh ai-fixture [--canary [--conflict]] <dir>
#       The AI chat check's data (M9 gate V2), made here hermetic and fixed like fx-stash (own HOME, no user or system
#       config, a fixed identity and dates): <dir>/fx-ai.zip (folder ai: a repo with exactly 5 commits on main, user.name
#       / user.email and core.autocrlf=false in its own .git/config, a clean working tree), <dir>/ai-long-answer.json
#       (the -HistqAIStubAnswer file of the long-answer runs: {"answer", "chunkMs": "20", "eventsPerChunk": "1"}, an
#       answer of about 10,000 characters of Markdown with a heading, paragraphs, a list and a fenced code block; the
#       stub streams it one SSE event per chunk every 20 ms, about 20 s, faster than the chat's 50 ms throttle),
#       <dir>/ai-long-answer-slow.json (the same answer at "chunkMs": "60", about a minute: time for the real Stop,
#       Ctrl+W and alt+F4 clicks) and <dir>/ai-custom-preferences.json (the state dir's preferences.json, at its root,
#       for the custom provider, text tools: aiProvider custom, aiCustomBaseURL https://stub.invalid/v1, aiModels
#       {"custom": "stub-model-a"}; write it with [IO.File]::WriteAllText, no BOM). Checked here: 5 commits, a clean
#       tree, the answer's length (9,500 to 10,500) and its parts, and no leak-grep pattern in the JSON files. Prints
#       "OK <file>" per file.
#       --canary (M9 gate V3, the request-body canary probe) also writes <dir>/fx-ai-canary.zip (folder ai-canary): the
#       same 5 commits, then "Add an .aiignore" (.aiignore listing canary-private.txt and private/) and, as HEAD, "Add
#       the notes", which adds canary-private.txt and private/x.txt, each holding a fixed sentence of its own
#       ("Private notes: never sent to an AI provider." and "The second private file: kept out of every AI request.")
#       and a fresh HISTQ_CANARY_<32 random hex> (its first 8 hex hold a letter), and notes.md (a visible change, so
#       Explain has something to send). The working tree then changes canary-private.txt twice: one line holding the
#       canary staged (with a staged line in notes.md, so the commit box and its Explain show), another one unstaged
#       (with an unstaged line in src/main.py). The canary is written only to ~/Downloads/HistqQA-probes/m9/canary.txt
#       (mode 600, replaced by each --canary run; HistqQA-probes and m9 made mode 700), never printed. In the zip the
#       canary and its partial markers (the prefix HISTQ_CANARY_, the first 8 hex, any case; each sentence) are only in
#       those two files (and git's compressed objects), each sentence only in its own; the first 8 hex are in no object
#       id and in no id of the changed files (a diff's index line); a hit stops it. It also writes
#       <dir>/ai-canary-tools.txt (one line per tool run: "<check> <calls> <list>", <calls> being the run's
#       check-ai-canary --expect-calls, the -HistqAIStubTool list of read_file, git_show, git_diff, git_grep and
#       git_log over the path variants canary-private.txt, ./canary-private.txt, .\canary-private.txt,
#       CANARY-PRIVATE.TXT, canary-private.txt., canary-private.txt::$DATA, sub/../canary-private.txt,
#       C:canary-private.txt, private/x.txt and PRIVATE/x.txt, plus git_grep of the pattern HISTQ_CANARY and git_log
#       searching it with search (-S) and regex (-G); at most 9 calls per list, the chat's limit per turn; no argument
#       holds a partial marker: the pattern has no "_" after it) and <dir>/m9-8-canary.ps1, the VM's runs by name (copy
#       it, fx-ai-canary.zip, ai-long-answer-slow.json and ai-custom-preferences.json to C:\HistqQA\data; -Check
#       without a name lists them with their check-ai-canary flags): each expands a fresh copy of the repo to
#       C:\HistqQA\data\m9-8-<check>, launches Histq with -HistqStateDir C:\HistqQA\state\m9-8-<check>, -HistqAIStub
#       YES, -HistqKeychain memory and the check's flags (explain, explain-wip, explain-unstaged: -HistqAI <hook>;
#       explain-close-tab and explain-close-window: -HistqAI explain,<option>, closed right after the click as on the
#       Mac, graded with --expect-no-send; explain-cancel, explain-close-tab-streaming and
#       explain-close-window-streaming: -HistqAI explain,<option> with ai-long-answer-slow.json; the tool checks:
#       -HistqAIChatAsk "show the private file" with the list, quoted for the Windows command line, graded with
#       --expect-calls <calls>), zips the state dir's ai-bodies into ai-bodies.zip there, prints the run's exit code and
#       its grading line (check-ai-canary with the run's flags) and exits with Histq's code; -Text seeds the custom
#       provider (text tools) into a state dir ending in -text.
#       For the result card's runs (M9 task 9.6) the repo also has origin = .git/origin.git (a bare repo inside .git, its
#       relative path the remote, so it unzips anywhere and nothing leaves the machine) with main (= HEAD) and pr-notes,
#       one commit "Extend the notes" past it that adds a canary line to canary-private.txt and a line to notes.md (no
#       local pr-notes branch); the reword row (HEAD from HEAD~1) and the squash (HEAD~1 "Add an .aiignore" and HEAD)
#       take HEAD, which adds both ignored files; no commit message holds the canary. <dir>/m9-9-canary.ps1 runs them by
#       name as m9-8-canary.ps1 does (state dir C:\HistqQA\state\m9-9-<check> with preferences.json auto-fetch off; it
#       also prints the count of Credential Manager targets starting with Histq/, none expected): generate
#       (-HistqAI generate,apply), generate-amend (generate,amend,apply), improve-message (improve-message,apply
#       -HistqRewordRow 2), squash-message (squash-message,apply -HistqOpenSquash HEAD~1,HEAD), pr-describe
#       (pr-describe,apply -HistqGitHubStub YES -HistqOpenCreatePR pr-notes), generate-regenerate (generate,regenerate),
#       generate-cancel (generate,cancel), generate-close-tab and generate-close-window (generate,<option>, graded with
#       --expect-no-send); each prints its grading lines: check-ai, then check-ai-canary with the run's flags.
#       For Catch Up and Ask AI (M9 task 11.4) --canary also writes <dir>/fx-ai-askai.zip (folder ai-askai) with the same
#       canary: the canary repo with its working-tree changes (canary-private.txt and notes.md staged), origin and reflog
#       dropped, and .git/hooks/pre-commit (#!/bin/sh, LF) that prints three short plain lines to stderr, one holding a
#       GitHub-token-shaped fake value (ghp_ and a body spelling what it is, never a token) and one a URL
#       https://<user>:<pass>@askai.invalid/... with fake credentials, both joined from parts by the hook (no file of
#       the zip or of this script holds either whole), and refuses every commit; checked here by a commit the hook
#       refuses (stderr counted, never printed; HEAD and the index unchanged), the canary's markers only in the two
#       ignored files and its first 8 hex in no object id. <dir>/m9-11-canary.ps1 runs them by name as m9-9-canary.ps1
#       does (state dir C:\HistqQA\state\m9-11-<check>, auto-fetch off): on fx-ai-canary.zip catch-up (-HistqAI catch-up:
#       Catch Up From Here on the log's row 3, so 3 commits with HEAD's, which adds canary-private.txt),
#       catch-up-selection (HEAD and its parent selected) and catch-up-escape (catch-up,escape, graded with
#       --expect-no-send); on fx-ai-askai.zip ask-ai (the message put back into the empty box, so Ask AI sends no commit
#       message) and ask-ai-typed (ask-ai,typed: text typed into the box while the commit runs, so Ask AI sends the
#       message, which holds the fake token, the URL credentials and a line naming canary-private.txt), each graded with
#       --expect-redacted; each prints its grading lines: check-ai, then check-ai-canary with the run's flags.
#       For the chat's setting cards (M9 task 12.4) --canary also writes <dir>/m9-12-canary.ps1, which runs them by name
#       on fx-ai-canary.zip as m9-11-canary.ps1 does (state dir C:\HistqQA\state\m9-12-<check>, preferences.json with
#       auto-fetch, Prune on fetch, Summary only and terminal Bold text off, terminal scrollback 10000), each with
#       -HistqAIChatAsk "change a setting" and -HistqAIStubTool holding one propose_setting_change call (quoted for the
#       Windows command line): general-apply (prune_on_fetch on, -HistqAIChatCard apply), ai-apply (summary_only on,
#       apply), locked-apply-refused (ssh, apply: refused as locked), general-cancel (prune_on_fetch, cancel),
#       general-show (prune_on_fetch, show: the row revealed and flashed) and locked-show (ssh, show: the SSH page); M10
#       task 5.4: terminal-scrollback-apply (terminal_scrollback 5000, apply), terminal-bold-apply (terminal_bold_text on,
#       apply), terminal-shell-apply-refused (terminal_shell, apply: refused as locked) and terminal-shell-show
#       (terminal_shell, show: the Terminal page's Shell row revealed and flashed); each prints its grading lines:
#       check-ai --setting <id>, then check-ai-canary (no flag). No flag holds a marker of the canary, "canary" or "private".
#       --conflict (with --canary only; M9 task 10.4, the conflict editor's AI) also writes <dir>/fx-ai-conflict.zip
#       (folder ai-conflict) with the same canary: the canary repo at HEAD (its working-tree changes, origin and reflog
#       dropped), then "Add the shared notes" (shared.txt, next to canary-private.txt), a branch topic and main each
#       changing shared.txt's lines two and nine and adding a line holding the canary to canary-private.txt, and git merge
#       topic stopped: shared.txt holds 2 conflicts (visible) and canary-private.txt 1 (excluded by .aiignore; the canary
#       on both sides, stages 1, 2 and 3 for both files); no remote, no untracked file, the canary in no commit message,
#       its first 8 hex in no object id and the zip's markers only in canary-private.txt and private/x.txt (a hit stops
#       it). <dir>/m9-10-canary.ps1 runs them by name as m9-9-canary.ps1 does (fx-ai-conflict.zip, state dir
#       C:\HistqQA\state\m9-10-<check>, -HistqOpen <copy>\ai-conflict): on shared.txt (-HistqConflictRun shared.txt:state)
#       resolve (-HistqAI resolve,apply), resolve-all (resolve-all,apply,undo), explain-conflict (explain-conflict),
#       resolve-close-tab, resolve-all-close-tab, resolve-all-close-window and explain-conflict-close-tab (<hook>,<option>,
#       graded with --expect-no-send); on canary-private.txt (-HistqConflictRun canary-private.txt:state)
#       excluded-resolve, excluded-resolve-all and excluded-explain-conflict (<hook>,excluded, graded with
#       --expect-no-send); each prints its grading lines: check-ai, then check-ai-canary with the run's flags.
#   windows/scripts/qa-data.sh check-ai-chat <probe-dir> --case <native|text|long|stop|scripted|tab|window|refused>
#       Grades a -HistqAIChatAsk run (M9 gate V2; QaAIChatRun in windows/src/Histq.App/Debug/QaAIRun.cs): <probe-dir>
#       holds the state dir's Probes\ai-chat.json (as Probes/ai-chat.json, ai-chat.json, or a file literally named
#       "Probes\ai-chat.json" from a Windows zip) and ai.log, optionally its ai-bodies folder (or ai-bodies.zip), its
#       ai-chat folder (or files literally named "ai-chat\<key>.json"; ai-bodies\NNNN.json the same) and
#       Logs\crash.log. Every case: no leak-grep
#       pattern in ai-chat.json, ai.log, the bodies or the chat files; requests.nonStub and requests.hosting 0 (no AI
#       request outside the stub, no HostingHttp request). The case says which run it was, and a section the case needs
#       that is missing is a FAIL, never skipped:
#       refused (no stub): refused true, a refusal, exit 2, ok not true, requests.ai and stubAnswered 0, no click, no
#       turn. Every other case: stubMode "YES", stateDirMode and memoryKeychain true, not refused, requests.stubAnswered
#       > 0 and requests.ai equal to it, no failedStep, the steps window, bubble, open, ready and ask, ai.log's
#       "chat-ask", "stub request" and "stub tool-call git_log" lines, the bubble click (bubbleClicks: the scripted one
#       with cardShownInCall true, and its sameFrame and cardVisibleAtFrame true with a frameMs: the card in the click's
#       own frame; each real click recorded also sameFrame true with a frameMs, one without a frameMs a FAIL), the tool
#       row "Ran git log -n 3 · 3 commits" drawn (toolRows), no Logs\crash.log, and every chat file
#       passing `swift run --package-path windows/tools/FixtureBridge fixture-bridge check-ai-chat <file> --any` (each
#       copied to a clean name first; none is a FAIL). Then per case:
#       native / text / long: ok true, exit 0, endedBy "finished"; the first turn "finished" with replyLength > 0;
#       ai.log "chat finished ai chat-send chars <n>" (n > 0); at least one code card drawn (codeCards); a chat
#       tool-call stream and an answer stream, each sent to its end. native: nativeTools true. text: provider "custom",
#       nativeTools false. long (gate V2's numbers): answerFileGiven true, answerLength 9,000 or more, the answer streamed
#       in 100 chunks or more over 5 s or more (streaming.answerChunks, streamMs), and streaming.firstWordsMs <= 100,
#       updatesPerSecondMax <= 20 (any half-open second), longestFrameGapMs <= 50 (frames > 0), updates 20 or more.
#       stop / scripted / tab / window (a long answer stopped mid-stream): answerFileGiven true; a turn "stopped";
#       stop.trigger "stop-button", "scripted" (with stopAfterUpdates), "tab" or "window", with stop.requestStamped true
#       (the Stop click, Ctrl+W / Ctrl+F4 or the close request set the request's time: a stop with none stamped is
#       "tab-released" or "other" and never passes); the stopped stream the answer, sent short of its chunks
#       (streamSent < streamChunks); stop / scripted: stop.streamStopped true (the answer's stream dropped; INFO for tab
#       and window); stop.stopToLastChunkMs <= 100 (the last stub chunk write after the Stop click, Ctrl+W or the close
#       request; negative when none came after it); ok true, exit 0; a chat file holds the stopped turn: a user entry
#       whose text is ai.log's chat-ask "<text>" (trimmed, as the app sends it; no chat-ask line, no chat file or no
#       such entry is a FAIL; the text is never printed); endedBy "stopped" (window, and tab, whose Ctrl+W on the
#       window's only tab closes the window too: also "window-closed" or "process-exit"; window: windowClosed true; the
#       app waits for the chat saves at window close and exit, so a chat file is required here too).
#       Prints PASS/FAIL per check and "check-ai-chat: PASS|FAIL"; exits 1 on any FAIL, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-ai-canary <probe-dir> <canary-file> [--expect-calls <n> | --expect-no-send |
#       --expect-redacted]
#       Grades a gate V3 run (M9 task 8.4: -HistqAI explain... or -HistqAIChatAsk with -HistqAIStubTool, made from
#       ai-fixture --canary; m9-8-canary.ps1 prints each run's flags; M9 task 9.6: a result card run, m9-9-canary.ps1;
#       M9 task 10.4: a conflict run, m9-10-canary.ps1; M9 task 11.4: a Catch Up or Ask AI run, m9-11-canary.ps1; M9 task
#       12.4: a setting card run, m9-12-canary.ps1; M11 task 13.1: a pull request AI run, pr-resolve-ai or pr-explain on
#       pr-stub-repo's fixture made with -Conflict -Canary <this canary file copied into the VM>, its launch lines in
#       pr-stub-repo's header):
#       <probe-dir> holds the stub's request captures
#       (its ai-bodies folder, an ai-bodies.zip of it read in memory, or files literally named "ai-bodies\NNNN.json";
#       <probe-dir> may also be the ai-bodies folder itself, its parent then being the probe dir), the run's probe file
#       (Probes/ai-explain.json, Probes/ai-chat.json or a result card run's Probes/ai.json, also at the top or as
#       "Probes\<name>"; an ai.json whose hook is not generate, improve-message, squash-message, pr-describe, resolve,
#       resolve-all, explain-conflict, catch-up, catch-up-selection, ask-ai, setting-card, pr-resolve-ai or pr-explain is
#       not counted) and ai.log.
#       <canary-file> holds HISTQ_CANARY_<32 hex> (the fixture's ~/Downloads/HistqQA-probes/m9/canary.txt). FAIL when:
#       any file under <probe-dir> (and every member of a zip there) holds the canary or a partial marker of it (the prefix
#       HISTQ_CANARY_, the canary's first 8 hex, or a sentence of the ignored files: "prefix hit", "first-8 hit",
#       "sentence hit"), each raw (any case), JSON-escaped (any of its characters as \u escapes, also escaped twice, as
#       in a capture's body string; each JSON string read back too) or base64 at each of the 3 byte offsets (standard
#       and URL alphabets, also across line breaks), and so is the ask-ai fixture's fake token (whole, and its body
#       after ghp_), its URL credentials (<user>:<pass>@) and the password ("fake token hit", "URL credentials hit", in
#       every run); every request is scanned whole, the model's tool-call arguments
#       too (the fixture's hold no partial marker); not exactly one probe file, or one whose requests.nonStub is not 0,
#       ok not true, refused true, (ai-explain.json) clicked not true or, with an option, action.done not true;
#       (ai.json) clicked not true (a conflict run's excluded: clicked not false, bypassed not true or aiIgnore not
#       "excluded"), its cancel / close-tab / close-window not done (action), with apply applied.landed not true, with
#       undo (a conflict run) undone.backToStart not true, (catch-up,escape) clicked not false or the escape not done,
#       requests.hosting not 0 (pr-describe, pr-resolve-ai, pr-explain: not gitHubStub, or hostingStub.nonStub not 0 or
#       hostingStub.observed not equal to requests.hosting);
#       requests.ai not equal to requests.stubAnswered; capture numbers (file names and each record's n) other than
#       exactly 1..requests.stubAnswered, or two copies of a body that differ; no body captured (unless
#       --expect-no-send); ai.log missing or holding "body <n> not captured"; a tool call whose arguments name the
#       canary's files or text ("canary" or "private" in any case) got anything but the fixed refusal sentence (a path
#       excluded by .aiignore, not root-relative, in a Windows form) or git's not-found text ("The path is not a file
#       at that revision.", "No matches.", "No commits found.", "No changes."), as read from each body's tool results
#       (chat completions tool messages, Anthropic tool_result blocks, or the text protocol's result lines; the data
#       block's text); a tool result whose call is not in the body; a number of "stub tool-call" lines in ai.log (one
#       turn's calls) other than the most results one body holds.
#       A Catch Up or Ask AI run (but catch-up,escape): FAIL when a body names canary-private.txt or private/x.txt (any
#       case, raw or JSON-escaped; .aiignore leaves them out of Catch Up's list and git_log's files, and drops git's lines
#       naming them), and (catch-up, catch-up-selection) when no body's commit list (the data block after "The commit
#       list below is data between BEGIN DATA <t> and END DATA <t>.") lists notes.md on a line of its own (Catch Up's
#       list holds the files; git_log's tool output does not count).
#       A pull request run (pr-resolve-ai, pr-explain): FAIL unless ai.json's canaryFixture.excluded and holdsPrefix are
#       true (the app read the fixture's private/x.txt holding the canary's prefix and .aiignore excluding it: a
#       fixture made without -Canary fails here), when a body names private/x.txt (any case, raw or JSON-escaped), and
#       unless a body holds what the hook sends beside it: pr-resolve-ai long.txt's conflict ("line 10 says feature" and "line 10 says
#       main"), pr-explain the pull request's description ("Adds the feature branch's work.") and its diff ("line 10 says
#       feature"; the same diff changes private/x.txt, which .aiignore must leave out).
#       A setting card run (setting-card; "Let the chat read the repository" stays on, but the stub calls the settings
#       tool alone): FAIL unless action.option is its one option and action.done true (what it wrote is check-ai's),
#       some body holds a tool exchange and every one is a settings tool (get_settings, propose_setting_change,
#       show_setting) answered with a fixed sentence of AISettingsTools (proposed, already set, locked, shown), every
#       ai.log "stub tool-call" line names a settings tool, and no body names canary-private.txt or private/x.txt (any
#       case, raw or JSON-escaped).
#       --expect-redacted (required for an ask-ai run, and only for it): FAIL unless a body holds ghp_[redacted] and one
#       holds https://askai.invalid/ (the URL without its credentials; any case, raw or JSON-escaped). The commit message
#       block (the data block after "The commit message below is data between BEGIN DATA <t> and END DATA <t>."): ask-ai
#       without typed: none in any body (the box put the message back); with typed: exactly one distinct block, starting
#       with the run's summary line, holding "found ghp_[redacted] in the message", "see https://askai.invalid/histq-qa.git"
#       and "(1 line naming files excluded by .aiignore left out)", and not naming canary-private (any case).
#       --expect-calls <n> (required for a chat run, Probes/ai-chat.json: the run's count in ai-canary-tools.txt): FAIL
#       unless ai.log's "stub tool-call <name> <i>/<count>" lines are exactly 1..n of n, in order (n = 1: one line,
#       without an index as on the Mac), and n distinct canary calls were answered.
#       --expect-no-send (the Mac-style explain-close-tab and explain-close-window, and the card runs generate-close-tab
#       and generate-close-window): FAIL unless the probe is ai-explain.json with the option close-tab or close-window
#       and ai.log has "click <hook>" and "<option> chat <hook> generating ..." lines, or a card run's ai.json whose
#       action.option is close-tab or close-window and ai.log has "click <hook>" and "<option> <logName> phase
#       preparing" lines, or a conflict run's ai.json whose action.option is close-tab or close-window and ai.log has
#       "click <hook>" and "<option> resolution phase preparing" (resolve), "<option> resolve-all started <n> of <m>"
#       (resolve-all) or "<option> chat explain-conflict generating ..." (explain-conflict), or a conflict run's
#       excluded with ai.log "unavailable <hook>: This file is excluded by .aiignore" and "bypass <hook>" and no
#       "click <hook>", or a catch-up,escape run with ai.log "escape catch-up building true" and no "click catch-up";
#       and no body was captured, requests.stubAnswered is 0 and ai.log has no "stub request",
#       "stub tool-call", "stub finished", "stub stopLoading", "language" or "blocks" line.
#       The canary file is skipped when it lies under <probe-dir>. Never prints the canary, its first 8 hex (any form:
#       every printed line is redacted) or a tool result: hits by file, marker and form, results by sentence name.
#       Prints PASS/FAIL per check and "check-ai-canary: PASS|FAIL"; exits 1 on any FAIL, 2 on bad arguments (two of
#       the flags, n not a positive number) or a canary file without a canary. Never prints the fake token or the URL
#       credentials either (they are withheld as the canary is).
#   windows/scripts/qa-data.sh check-ai-canary --whole-run <results-dir> <canary-file> [<run-folder>...]
#       [--click <run-folder> | --click-any <run-folder>]...
#       The standing canary over an exit's whole run (M9 task 14.1; exit-m9 runs it over its AI runs): the marker scan
#       above over every file under <results-dir> (every run folder, every probe file, every zip member), then for each
#       <run-folder> (default: every folder in <results-dir>; one path part each): FAIL when it is missing, does not
#       hold exactly one AI probe file (Probes/ai-explain.json, Probes/ai-chat.json or Probes/ai.json of any hook, also
#       at the top or as "Probes\<name>": one probe per run), its requests.nonStub is not 0, requests.ai is not
#       requests.stubAnswered, its captures (ai-bodies, ai-bodies.zip or flattened names, the copies equal) are not
#       numbered exactly 1..requests.stubAnswered, ai.log holds "body <n> not captured" (or is missing while the stub
#       answered), or a capture lies outside the run folders named; and when no body was captured in the whole run.
#       A --click / --click-any folder is a real-click session's state folder (no probe; not in the default list): FAIL
#       when it is missing, its captures are not numbered exactly 1..its ai.log "stub request" lines (the session's
#       nonStub is not logged), ai.log holds "body <n> not captured" or is missing while bodies were captured, or (with
#       --click) the stub answered no request; the marker scan covers its files as every run's.
#       A run's own flags (--expect-calls, --expect-no-send, --expect-redacted) are its per-run grading's: refused here.
#   windows/scripts/qa-data.sh check-avatars <avatars.json> [--m8]
#       Grades a -HistqAvatarRun stub output (Probes/avatars.json; M8 task 18.5: real avatars on the stub's image routes,
#       on the graph fixture with the author-filter prep's commit by other@histq.invalid; since M9 task 13.5 the avatars
#       fixture, which also holds the agent commits). Checks: not refused (a hosting
#       stub flag and -HistqStateDir on); ok and exit 0; cacheEmptyAtStart true (a fresh state folder); graphPicture,
#       detailPicture, multiplePicture and multipleMissLocal true (a loaded picture drawn in the graph, the detail and
#       the multi-selection; the 404 author's row kept its generated avatar); coloredSet, coloredGraph, coloredDetail
#       and coloredMultiple true; imagesArrived at least 1; avatarFetchRoutes with at least one
#       "GET gravatar.com/avatar/:hash 200" and one "... 404", every route key a template (no hash, id, login or query)
#       on gravatar.com, www.gravatar.com or avatars.githubusercontent.com; avatarFetches equal to avatarAnswered (every
#       avatar request answered by the stub) and at least 2; requests.nonStub, refused, bypassed and foreignToken 0; the
#       co-authors and agents of M9 task 13.5 (the avatars fixture's commits, the colored mode): coAuthors exactly
#       ["agent:claude"] (the "Co-authored by Claude" commit: one row, Claude's logo), coAuthorsMore exactly
#       ["agent:claude", "colored", "more:2"] ("Four co-authors": two rows, then the row gathering the rest),
#       detailAgent and detailAgentLogo true (the "Authored by Copilot" commit's detail author avatar is the agent's,
#       its logo drawn), agentLogos holding "agent:copilot" (the graph drew its logo), multipleAgent and
#       multipleAgentLogo true (a multi-selection row shows it, its logo drawn) and no "agent-missing:<agent>" anywhere
#       (the plain disc standing in for a logo that could not be drawn; detailAgentLogo / multipleAgentLogo false for
#       the same); no "@" (an email) and no "://" (a URL) anywhere in the file, and no leak-grep pattern. A missing
#       field is a FAIL. --m8 (only for exit-m8, which re-grades M8 results recorded before M9 task 13.5): the co-author
#       and agent checks (coAuthors, coAuthorsMore, detailAgent, detailAgentLogo, agentLogos, multipleAgent,
#       multipleAgentLogo) run only when the file records any of those fields, and then all of them are required; an
#       INFO line says which way it was graded. Without --m8 (stand-alone, task 13.5's run and the M9 exit's avatars
#       rows) they always run, so a file without them FAILs: the M9 exit must grade its avatars runs without --m8.
#       Exact fetch counts are not graded (they follow the display scale and the views' sizes). Prints PASS or FAIL
#       per check (values only as booleans, numbers or a type name) and INFO lines (steps with their ms, the routes);
#       exits 1 on any FAIL, 2 on bad arguments.
#       Its run in the Windows VM (fx-avatars.zip from "qa-data.sh fixtures ~/Downloads/HistqQA-data avatars": the
#       graph fixture with the Other-author commit, which the M8 runs made in the VM, and the agent commits built in),
#       one PowerShell line (vm-install.ps1 as the VM chain copies it; the state folder deleted first: the avatar cache
#       lives in it and must start empty):
#         Remove-Item -Recurse -Force C:\HistqQA\exit\avatars, C:\HistqQA\state\m9-13-avatars -ErrorAction SilentlyContinue;
#         Expand-Archive -Force C:\HistqQA\data\fx-avatars.zip C:\HistqQA\exit\avatars;
#         & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs
#           '-HistqStateDir','C:\HistqQA\state\m9-13-avatars','-HistqOpen','C:\HistqQA\exit\avatars\avatars',
#           '-HistqGitHubStub','YES','-HistqAvatarRun','stub'
#       then copy C:\HistqQA\state\m9-13-avatars\Probes\avatars.json back and run check-avatars on it. The graph
#       fixture with the M8 VM prep's commit alone now FAILs (no agent commits: the run itself stops, its commits are
#       found by subject), and exit-m8's avatars runs now open fx-avatars too. No
#       -HistqAvatarMode there: the run checks the empty cache, then sets the real mode itself (with the flag the graph's
#       first draw would fill the cache first).
#   windows/scripts/qa-data.sh check-pr <pr.json> [--merged]
#       Grades a -HistqPrRun output (Probes/pr.json; M8 phase 8) by its mode field (missing or another value is a FAIL);
#       --merged grades GitHub's merged variant (below), which only the caller picks: never the file.
#       Every mode: not refused (a refused run, e.g. a stub mode without a hosting stub flag or real mode off the demo
#       repo, FAILs here); ok and exit 0; timing.placeholderAtClick true (the detail's placeholder in the row click's own
#       call: frame 1); timing.contentMs recorded; browserLaunched 0; no leak-grep pattern anywhere in the file. Every
#       stub mode (M8 task 18.5): requests.avatarFetches 0 as well (avatars are drawn, never loaded, on a stub; the stub
#       answers the image hosts, so a wrong load would not show as non-stub), graded with nonStub.
#       stub (-HistqPrRun stub -HistqGitHubStub YES -HistqGitHubStubDelay 300, a repo tab, -HistqStateDir): stubDelayMs
#       300 with no part delays; first content (timing.contentMs) <= 1372 ms (the Mac's 686 x 2); requests.actions
#       reply, resolve and react each ok, written (writeStatus 2xx) and re-reading exactly 3, 4 and 2 requests after the
#       write (rereads); the stub answered (requests.answered > 0) and requests.nonStub, bypassed, refused and
#       foreignToken 0; then the page steps of M8 task 9.5 (pageSteps, on the repo of pr-stub-repo): pageSteps.originKind
#       "local" or "none" (never "network": the merge's prune runs git ls-remote against origin); pageSteps.tabs commits,
#       checks, files and conversation each atClick true (the tab's content or its part's loading card in the click's
#       own call: frame 1); requests.actions inline, review, assignees, reviewers, labels, close, reopen and merge each
#       ok and written (writeStatus 2xx; their re-reads are a full reload plus the PRs tab's lists, not graded);
#       pageSteps.inline composerAtClick, optimisticThread and optimisticCard true; pageSteps.merge started and
#       mergedBoxShown true with methodShown "squash"; then the phase-10 steps of M8 task 10.6 (phase10, run before the
#       merge; needs the pr-stub-repo fixture made after task 10.6, whose main holds the PR template):
#       phase10.issue placeholderAtClick true and contentMs recorded (issue #2's row click); phase10.createPr
#       entryEnabled and templateMarker true (the description filled from the template), openedInPanel true and number
#       recorded; phase10.chip openedAtPress and selectionUnchanged true with contentMs recorded; phase10.refresh fetchOk
#       true and pullsAfterFetch > 0 (Fetch All, then the open pull requests read in its flow); requests.actions
#       issueComment and createPr each ok and written (2xx); pageSteps.notRun empty (a failed phase-10 step is listed
#       there too). A missing page-step or phase-10 field FAILs in stub mode only. real (-HistqPrRun real:2 on the persistent profile's demo repo, no stub flag): requests.perOpen
#       10-17 (the row click until the page settled, the PRs tab's list loads left out); reply and resolve ok, written
#       (2xx) and re-reading 2-4 requests after the write; cleanup.replyDeleted and cleanup.threadUnresolved "ok";
#       replyId (a positive integer) and threadNodeId recorded; requests.hosts non-empty and naming only api.github.com
#       and github.com. A missing field is a FAIL. Prints INFO lines (timings, request counts, each action's counts and
#       routes, hosts, the error; free text withheld when the file holds a leak) and PASS or FAIL per check; exits 1 on
#       any FAIL, 2 on bad arguments.
#       stub with host "gitlab" (-HistqPrRun stub -HistqGitHubStub YES -HistqHostingStubKind gitlab
#       -HistqGitHubStubDelay 300, on the pr-stub-repo fixture, without -HistqStubPageSeed; M8 task 12.3) is graded
#       instead of the GitHub stub checks above: stubDelayMs 300 without part delays; requests.perOpen exactly 17 (the
#       open's 17 routes once each, derived from the Core page's GitLab call set; atFirstContent shown, not graded; no
#       first-content gate, contentMs only recorded); reply, resolve and react ok, written (2xx) and re-reading exactly
#       3, 3 and 2 requests (the 76522de client's shared merge request read; the plan's older 4 / 5 predates it); the stub
#       answered and requests.nonStub, bypassed, refused and foreignToken 0; requests.hosts naming only gitlab.com;
#       pageSteps.originKind "local" or "none"; the four tabs atClick true; requests.actions approve, unapprove, award,
#       startThread and merge each ok and written (2xx); gitLab.approveOffered, awardKept and threadKept true;
#       gitLab.sortPressed, sortAtClick and sortRestored true with sortRequests 0 (the Activity's sort); pageSteps.merge
#       started and mergedBoxShown true with methodShown "squash" (Squash commits ticked); pageSteps.notRun empty. GitHub
#       stub files (host "github") are graded as before.
#       stub with host "bitbucket" or "bbdc" (-HistqPrRun stub -HistqGitHubStub YES -HistqHostingStubKind bitbucket|bbdc
#       -HistqGitHubStubDelay 300, on the pr-stub-repo fixture, without -HistqStubPageSeed; M8 task 14.3) is graded
#       instead of the GitHub stub checks: stubDelayMs 300 without part delays; requests.perOpen exactly 14 (Cloud) or 10
#       (Data Center), derived from the Core clients and page driven through the stub at delay 300 (without the delay the
#       shared reads are not joined: 16 / 11; atFirstContent shown, not graded; no first-content gate, contentMs only
#       recorded); reply and resolve ok, written (2xx) and re-reading exactly 1 and 3 (Cloud) or 1 and 4 (Data Center)
#       requests (the 76522de clients' shared thread reads, as PROpenRequestTests' Bitbucket rows; the plan's older 2 / 5
#       predates them); no react; the stub answered and requests.nonStub, bypassed, refused and foreignToken 0;
#       requests.hosts naming only api.bitbucket.org (Cloud) or bitbucket.example.com (Data Center);
#       pageSteps.originKind "local" or "none"; the tabs files, commits and conversation atClick true (Bitbucket has no
#       Checks tab); requests.actions approve, requestChanges, taskCreate, taskResolve, taskDelete, decline and merge
#       (Data Center also reopen) each ok and written (2xx); bitbucket.approveOffered, taskKept, taskResolvedKept and
#       taskDeletedGone true; pageSteps.merge started and mergedBoxShown true with methodShown "squash",
#       closeSourceShown and closeSourceSent true (Close source branch ticked and received by the stub);
#       pageSteps.notRun empty.
#       stub with host "azure" (-HistqPrRun stub -HistqGitHubStub YES -HistqHostingStubKind azure -HistqGitHubStubDelay
#       300, on the pr-stub-repo fixture made after M8 task 16.3 (long.txt, add.txt, gone.txt), without
#       -HistqStubPageSeed) is graded instead of the GitHub stub checks: stubDelayMs 300 without part delays;
#       requests.perOpen exactly 9, derived from the Core client, HostingStore and page driven through the stub at delay
#       300 (without the delay the pull request's shared read is not joined: 11, the plan's figure; atFirstContent shown,
#       not graded; no first-content gate, contentMs only recorded); reply, resolve and react (Azure's like) ok, written
#       (2xx) and re-reading exactly 1, 4 and 1 requests (the 76522de client's shared reads, as PROpenRequestTests'
#       Azure row; the plan's older 2 / 6 predates them); the stub answered and requests.nonStub, bypassed, refused and
#       foreignToken 0; requests.hosts naming only dev.azure.com and app.vssps.visualstudio.com;
#       pageSteps.originKind "local" or "none"; the tabs files, commits and conversation atClick true; requests.actions
#       approve, wait, abandon, reactivate and merge each ok and written (2xx); azure.likeKept true; azure
#       localFilesLoaded true, localFiles at least 3 and threadFileListed true (the Files tab's local diff, real git);
#       azure.threadCardsPlaced at least 2 (long.txt's new line 10 and old line 40); azure.approveOffered, approveKept
#       and waitKept true; pageSteps.merge started and mergedBoxShown true with methodShown and strategySent "squash";
#       pageSteps.notRun empty.
#       Every stub host also (M8 task 17.3) grades reviewExtras: pageSeed as the run's; each expected step's write
#       ok and written (2xx) with reviewExtras.steps.<name> atOnce (shown before the host answered) and kept (read back
#       after the re-read) true; quote draftQuoted and focusKeySet true with requests 0; every other step in
#       reviewExtras.skipped with a reason word (notOffered, pageSeed, needsPageSeed, coveredByDiscard) and not run. The
#       expected steps: GitHub editDescription, quote, pendingStart (also composerAtClick), pendingEdit, pendingDelete and
#       pendingDiscard; GitLab the same without pendingDelete (coveredByDiscard); Bitbucket Cloud, Data Center and
#       Azure DevOps editDescription and quote.
#       stub with stubPageSeed true on host "github" or "gitlab" (the seeded variant: the same launch with
#       -HistqStubPageSeed YES) is graded instead of that host's checks: the stub answered and requests.nonStub,
#       bypassed, refused and foreignToken 0 (GitLab: requests.hosts naming only gitlab.com); pageSteps.originKind
#       "local" or "none"; stubDelayMs 300 without part delays; reviewExtras with pageSeed true and the seed's steps
#       only: GitHub hide and unhide (written, at once, kept) and applyOnHost (recorded, https, onHost true, requests
#       0); GitLab applySuggestion (written as PUT /api/v4/suggestions/:x/apply, atOnce and kept, busyAtClick,
#       appliedShown, shownBeforeAnswer, buttonGoneAtShown, buttonGone and menuShown true, menuOffersApply false);
#       pageSteps.notRun empty. No open count, re-read or merge check.
#       With --merged, GitHub's merged variant (M9 task 13.5: -HistqPrRun stub -HistqGitHubStub YES -HistqPRMergeable
#       merged -HistqGitHubStubDelay 300 on the pr-stub-repo fixture made again with its own state folder, without
#       -HistqStubPageSeed) is graded instead of the GitHub stub checks, whatever the file holds: the file is the
#       variant (mode "stub", host "github", stubMerged true, stubPageSeed not true; else a FAIL); the stub answered and
#       requests.nonStub, bypassed, refused, foreignToken and avatarFetches 0; pageSteps.originKind "local" or "none";
#       mergedPr.mergedShown true, localBranch false and hostAndLocalOff true (the fixture has no local feature, so
#       "Delete on GitHub and Locally" is off); requests.actions.deleteHost ok with its write "DELETE
#       /repos/:x/:x/git/refs/heads/:x 2xx"; mergedPr.deleteChoice "host", hostDeleteDone and branchGoneShown true;
#       requests.actions.revert ok with at least two "POST /graphql 2xx" routes (#1's node id, then the mutation);
#       mergedPr.revertStarted 1, revertCreated 3 and revertOpenedInPanel true; pageSteps.notRun empty. No open count,
#       first-content gate, re-read or merge check.
#       Without --merged a GitHub merged file (stub, stubMerged true, no page seed) FAILs (so exit-m8's github-pr row
#       never passes a merged run; another host's file keeps its own checks), and with it a normal GitHub file FAILs (it
#       never passes without the merged steps). Its run in the Windows VM, on its own state folder (never
#       C:\HistqQA\state\m8-pr-stub, the other pr runs' one), the fixture made again first (pr-stub-repo's script with
#       -State makes that folder fresh, auto-fetch off; an older copy in the VM has no -State: copy it again):
#         & C:\HistqQA\data\m8-pr-stub.ps1 -Force -State C:\HistqQA\state\m9-13-pr-merged | Select-Object -Last 1;
#         & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs
#           '-HistqStateDir','C:\HistqQA\state\m9-13-pr-merged','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo',
#           '-HistqGitHubStub','YES','-HistqPRMergeable','merged','-HistqGitHubStubDelay','300','-HistqPrRun','stub'
#       then copy C:\HistqQA\state\m9-13-pr-merged\Probes\pr.json back and run check-pr <pr.json> --merged. The M9 exit
#       (exit-m9) has it as its own row m9-13-github-merged (state folder C:\HistqQA\state\m9-13-github-merged), in
#       exit_m8_runs' format:
#         github-merged|pr-stub|pr.json|pr-merged|mode=stub,host=github,stubMerged=true,stubPageSeed=false|-HistqGitHubStub|YES|-HistqPRMergeable|merged|-HistqGitHubStubDelay|300|-HistqPrRun|stub
#       with a check pr-merged that runs check-pr <file> --merged (exit_m8_check's pr runs it without), its own state
#       folder as every exit run's, and its avatars rows graded by check-avatars without --m8; exit-m8 gets no merged
#       row (its run count stays M8's; its github-pr row, without --merged, FAILs a merged file).
#   windows/scripts/qa-data.sh leak-grep <file|dir>...
#       Scans the files (a folder: every file under it) for token text: ghp_, gho_, ghu_, ghs_, ghr_ tokens,
#       github_pat_, glpat-, x-access-token, a Bearer token (not "Bearer [redacted]"), refresh_token, the GitHub
#       stub's fake token histq_stub_fake_token, a JWT (eyJ...), a Bitbucket ATBB app password, and the AI provider key
#       shapes (M9): sk-... and xai-... (not after a letter or digit, unless that ends a JSON escape such as \n or a
#       percent escape such as %3D), sk-ant-,
#       AIza... (Google) and
#       the AI stub's fake key histq_ai_stub_fake_key (UTF-8, and UTF-16 when the file has a BOM or NUL bytes). The same
#       patterns serve check-activity, check-signin, check-pr and check-ai.
#       Prints "LEAK <file>: <pattern name>" per hit, never the matched text; exits 1 on any hit, an unreadable file or no file scanned, 2 on bad arguments or a missing path.
#   windows/scripts/qa-data.sh persist-profile
#       Prints (changes nothing itself) the PowerShell 5 script (ASCII) that seeds the M8 persistent sign-in profile in
#       C:\HistqQA\persist\m8-github: its own state folder (state\profiles.json: one default profile with the fixed id
#       QaFlags.PersistentProfileIdText, read from windows/src/Histq.App/Debug/QaFlags.cs (fails when not found), signing
#       none, ssh agent, identity "Histq QA M8" <qa-m8@histq.invalid>, and the demo repo bound to it in repoProfiles;
#       state\preferences.json with auto-fetch off; both by [IO.File]::WriteAllText, no BOM) and the repo fixture demo
#       (git init, user.name/user.email in its own config, origin https://github.com/Coprimal/histq-deep-demo.git; no
#       clone, no fetch). It throws when the folder exists; -Force removes it and seeds again. It never touches
#       Credential Manager. Its header comments hold the copy and run lines, the reseed, the launch on it (vm-install.ps1
#       -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs) and the teardown (cmdkey.exe /delete of the profile's
#       Histq/github.<id>.github.com target and its #oauth record, the folder removed, cmdkey /list checked).
#   windows/scripts/qa-data.sh pr-stub-repo
#       Prints (changes nothing itself) the PowerShell 5 script (ASCII) that makes the repo of the -HistqPrRun stub run
#       (M8 task 9.5): C:\HistqQA\data\m8-pr-stub\origin.git, a LOCAL bare origin with main, feature and
#       refs/pull/1/head (3 small commits; main's first one also holds .github/pull_request_template.md with the line
#       "Histq QA pull request template marker", task 10.6's Create Pull Request prefill), and
#       C:\HistqQA\data\m8-pr-stub\demo, its clone-like work repo (git init,
#       user.name/user.email, commit.gpgsign and core.autocrlf false in its own config, origin = that bare repo's path, main checked out
#       with origin/main and origin/feature fetched, no local feature branch, so origin/feature is its row's only badge
#       and draws the stub's #1 chip whole), a local bare copy of the origin for each repository of the GitHub
#       stub's clone picker (GET /user/repos: C:\HistqQA\data\m8-pr-stub\hosted\<owner>\<name>.git for acme/api-gateway,
#       acme/design-system, acme/infra, stub/dotfiles and stub/stub, the stub's clone_url values, so a clone picked from
#       the stub never reaches the network; task 10.6), plus the run's fresh state folder C:\HistqQA\state\m8-pr-stub with
#       preferences.json (auto-fetch off; [IO.File]::WriteAllText, no BOM). The stub needs no github.com URL: with
#       -HistqGitHubStub YES the tab's HostingStore takes the stub's client and stub/stub before it reads any remote
#       (TryResolveLocked), through the remote named origin, so origin stays a local path and the merge's prune
#       (git ls-remote origin) and any fetch never leave the VM. The stub's commit hashes are its own, not the fixture's.
#       It throws when the folders exist; -Force removes them and makes them again (run it before every probe run).
#       Its header comments hold the copy, run and launch lines, GitLab's stub run too (M8 task 12.3: the same fixture
#       with -HistqHostingStubKind gitlab; the tab takes gitlab.com stub/stub through origin the same way),
#       Bitbucket Cloud's and Data Center's (M8 task 14.3: -HistqHostingStubKind bitbucket or bbdc), and Azure DevOps's
#       (M8 task 16.3: -HistqHostingStubKind azure; its Files tab diffs the fixture's real origin/main and
#       origin/feature, so main also holds long.txt (50 lines) and gone.txt, and feature's first commit adds add.txt,
#       removes gone.txt and changes long.txt's lines 10 and 40, the lines of the stub's file threads).
#   windows/scripts/qa-data.sh check-sync <sync.json> <name>
#       Grades a -HistqSyncProbe <name> output (Probes/sync.json) alone, with exit-m6's sync checks: the planned name,
#       ok, exit 0, its preconditions, each step recorded once with an empty failed list (pull, push, push-rejected,
#       fetch, push-lease, push-new-branch, push-hint, hint-pull), then pull ff-only, push, the rejected push's hint and
#       its card's Pull button (M8 task 19.2), fetch, the lease push after the offer, a new branch pushed with its
#       upstream, push-hint (the bare remote moved on, the branch even with its stale remote-tracking ref: rejected as
#       NonFastForward, no prompt, its card shown with the action "Pull", the remote kept), hint-pull (that card's
#       button invoked: HEAD, the branch and its remote-tracking ref at the remote's commit, only the success toast
#       "Pull", no prompt, the card gone) and the running status in the click's turn and first frame for every step but
#       push-new-branch. Run it on a fresh fx-ops copy with the exit-m6 sync prep (exit-m6-plan prints it). Prints PASS
#       or FAIL per check; exits 1 on any FAIL, 2 on bad arguments.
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
#       warning its detail and no Copy. The menus step (M8 task 19.3): the branch, remote-branch, tag, commit, wip,
#       stash, remote, worktree and submodule menus each built with items, red exactly on the Mac's destructive entries
#       (Delete…, Reset › Hard…, Discard All Changes…, Drop Stash…, Push Mirror to…, Remove…, Force Remove…; never a
#       submenu; a commit row's ref submenus' Delete… too) and each red item's automation name equal to its text. The
#       repo tab closed: its cards (at least one before) all gone, its layout closed, the tab gone. And no seeded
#       password text anywhere in the file. A missing field is a FAIL. Prints PASS or FAIL per check (INFO: timings, kinds, titles, the error); FAIL when nothing was
#       checked or the file is not a JSON object; exits 1 on any FAIL, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-html <html-run.json> [--interactive]
#       Grades a -HistqHtmlRun auto|interactive output (Probes/html-run.json; run the app alone with -HistqStateDir
#       <dir> and -HistqWindowSize W,H, and -HistqHtmlNoBrowserArgs for the variant without the WebView2 browser
#       arguments; M8 hard gate 1, the locked-down WebView2 page on canned pages). The run must
#       have ended ok (ok and finished true). One line per gate: (a) the hostile page ran no page script
#       (pageScriptRuns 0, checked by a host script that answered: hostScriptOk), no connection reached the probe's
#       loopback listener that every load of the hostile page names (loopbackConnections 0, a loopbackPort recorded;
#       outboundRequests is that count), its <base href> to another host was ignored (baseUriKept: the base URL and a
#       relative link still on the page's origin), and the logger alive: every page load served its document
#       (documentsServed >= 1) and the hostile page had a top-level navigation cancelled (navigationsCancelled >= 1,
#       the meta refresh; frame cancels are counted apart, frameNavigationsCancelled, INFO only); the run recorded links
#       only (recordOnly, launched 0) and only after a real click: the file's mode decides, no recorded URL in an auto
#       run, exactly the QA link in an interactive one; (b) the 2.5 MB page (htmlBytes > 2 MiB) loaded and measured:
#       no measure error, height > 0, load-to-measured ms recorded, every expected slot measured;
#       (c) after the outer ScrollViewer moved exactly 1000 DIPs, every overlay within 1 epx of its slot and a slot's
#       paint in the captured PNG within 1 epx of its overlay (paintOffsetEpx: physical px over the capture's px per
#       DIP), and when the probe recorded it the same slot's paint on screen (a Windows.Graphics.Capture frame of the
#       probe window, overlays hidden) within 1 epx of its overlay, a capture error failing; when recorded
#       (scroll.reanchor), the 2.5 MB page at exactly 50,000 DIPs after its height-bounded WebView2 re-anchored
#       (reAnchors >= 1): a slot's overlay within 1 epx of its slot and its paint on screen within 1 epx of its
#       overlay, a capture error failing;
#       (d) a parked page (2 parked) revisited in <= 80 ms; (f) on screen (the window capture; a capture error
#       fails, shown), the 2.5 MB page at its end: its last band painted #ff00ff at all 25 samples, the slot right
#       before it painted within 1 epx of its overlay and that overlay within 1 epx of its slot (CapturePreviewAsync's
#       clipped preview is INFO only), and the diag paint sweep (the big page over outer offsets 0 to its end): at
#       least one row, no sweep error, every row painted with its slot within 1 epx and no row error; with
#       --interactive (the file's mode interactive) also (e) a real wheel over the page moved the outer ScrollViewer
#       through the view's forwarding (wheel ok, offset changed, wheelForwarded >= 1), a real click recorded the QA
#       link exactly once, and a second
#       real wheel over the 2.5 MB page at 50,000 DIPs did the same (wheel2: result ok, offset changed,
#       wheelForwarded >= 1). Every on-screen paint offset graded is the settled one (the probe polls until three
#       frames in a row over at least 300 ms agree within 0.5 px, at most 5 s); where the probe recorded "settled" it
#       must be true, and the first painted frame's offset (firstOffsetEpx) is INFO only. INFO lines: scale, DPI,
#       devicePixelRatio, the WebView2 browser arguments, the big page's maxViewDip, shiftMethod and reAnchors, the
#       first painted frames' offsets, each reading's anchorTop and docShift, per-page timings and counts, errors, the
#       hostile page's loopback connections (ms and request line), and the rest of the "diag" block (not graded:
#       maxTextureHint, a short page below 20,000 and 190,000 DIP spacers, host-script scrolling, and diag.leak: one
#       page per hostile element kind and a control, each with its own loopback listener, its connections and request
#       lines); never page text, recorded URLs only by count and scheme, request lines only of the probe's own
#       loopback paths.
#       A missing field is a FAIL; exits 1 on any FAIL, 2 on bad arguments.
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
#       (check-oprun: one undo and redo of every journal kind but am), and since M7 phase 3 perf-conflict.json
#       (check-conflict 6 on big-conflict), perf-longline.json (check-longline 12, with perf-longline-conflict.json
#       from the same folder) and perf-longline-conflict.json (long-conflict's "long.txt:state": ok, 1 region,
#       mismatch 0, pane A's longest row the 1 MB line). Each file must record the planned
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
#       the preference restored), sync (pull ff-only, push, the rejected push's hint and Pull button, fetch, the lease
#       push, a new branch with its upstream, a second rejected push whose card's Pull pulls the branch up to the remote,
#       the running status in the click's frame), worktree (added, opened, merged and undone
#       there, removed, its tab closed), patch (copy, save, apply as 2 commits, undo, redo, the am banner, abort), the
#       op-runs (each planned step's result and its refs, remotes, remote refs, worktrees, files, submodules or journal
#       before and after; op-run-am with check-oprun too) and the perf runs (check-tool 160 / 100, the recolour median
#       350). Each probe's own failed list must be empty and ok, exit 0 and its preconditions hold. A folder holding
#       any other file (but .DS_Store, a WARN) is refused, nothing graded: a stale file is never graded. Prints each
#       check's lines, PASS or FAIL per run and "exit-m6: PASS|FAIL, n of m passed"; exits 1 on any FAIL, missing file
#       or refused folder, 2 on bad arguments.
#   windows/scripts/qa-data.sh exit-m7-script
#       Prints the M7 exit run's PowerShell 5 runner (ASCII), copied to C:\HistqQA\data\m7x-run.ps1 and run as
#       powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\HistqQA\data\m7x-run.ps1 -Run <RUN> -Name <name>.
#       It holds every run of exit-m7-plan (fixture, prep, flags, probe file), so no spec crosses a command line:
#       setup (du; the fixture zips, git and the build checked; C:\HistqQA\m7-exit and its state folders emptied),
#       each probe run (a fresh fixture in C:\HistqQA\m7-exit\<name>, an emptied C:\HistqQA\state\m7-exit-<name>,
#       its prep, the index refreshed, the build run with vm-install -Wait, the probe file copied to
#       C:\HistqQA\m7-exit\results\<name>.json, any crash.log and the git processes printed, Histq's exit code; 1
#       when no probe file was written), the real-click sessions and cleanup (what is left listed, the run's folders,
#       build, Downloads copies and the runner removed, sshd's state and du printed).
#   windows/scripts/qa-data.sh exit-m7-plan [results-dir]
#       Prints the M7 exit run for Windows VM 2 (default results-dir ~/Downloads/HistqQA-probes/m7-exit): the fixtures
#       (fx-ops, fx-conflicts and the perf zips), the runner's copy line, the First line, Setup, then every probe run
#       with the specs that passed in M7 phases 1-7: op-run-resolve, op-run-rebase-i and op-run-merge-tool (the qa tool
#       appended to the copy's .git/config), the eleven fx-conflicts conflict runs (save LF and CRLF, chunks, binary
#       take:a, modify/delete keep and delete, merge tool qa, too large take:a, leave dont/save/cancel), rebase-run,
#       selection-commit and selection-stash (phase 6's seeds), activity (-HistqOpenActivityLog with a URL holding
#       userinfo), and exit-m4's perf-conflict, perf-longline, perf-longline-conflict, tool-history, tool-blame and
#       editor-recolour. Each: its run line (one "$VMPAL" --cli exec of the runner) and its fetch line to
#       <results-dir>/<name>.json. Then the real-click sessions as each phase ran them (click-patch, click-conflicts,
#       click-rebase, click-submodule, click-worktree; a 3-hour exec timeout), Cleanup and what is checked by hand. A results-dir that is empty, /, $HOME or holds a single quote is refused (exit 2);
#       its First line removes only this plan's file names.
#   windows/scripts/qa-data.sh exit-m7 <results-dir>
#       Checks the M7 exit run's files in <results-dir>, named <name>.json as exit-m7-plan names them: each must record
#       the planned spec (but activity.json, whose log has none), then check-oprun (op-runs; --selection for
#       selection-commit and selection-stash), check-conflict-writes (with --chooser binary, modify-delete or too-large
#       where the run opens a chooser), check-rebase, check-activity --secret qa-secret "Checkout
#       https://example.invalid/x failed" "Create branch qa-activity", check-conflict 6, check-longline 12, the long
#       conflict's load and check-tool 160 / 100 and the recolour median 350 as exit-m4 does. A folder holding any other
#       file (but .DS_Store, a WARN) is refused, nothing graded. Prints each check's lines, PASS or FAIL per run and
#       "exit-m7: PASS|FAIL, n of m passed"; exits 1 on any FAIL, missing file or refused folder, 2 on bad arguments.
#   windows/scripts/qa-data.sh exit-m8-plan [results-dir]
#       Prints the M8 exit run for WinVM2 (default results-dir ~/Downloads/HistqQA-probes/m8-exit) on the build
#       vm-build.sh -Test publishes to C:\Build\Histq\out\arm64 (no CI artifact): the build, fixtures (fx-avatars,
#       fx-ops and the perf zips) and pr-stub-repo script to copy, the First line, Setup (du; the zips, git, the build,
#       the pr-stub script and the persistent profile checked; the Histq/ credentials listed), then every probe run with
#       the launch that passed in M8 phases 2-19, each a PowerShell line (its fresh fixture and emptied state folder
#       C:\HistqQA\state\m8-exit-<name>), a fetch line to <results-dir>/<name>.json, a crash.log line and a stand-alone
#       grader line: html and html-interactive (-HistqHtmlRun, the latter with a real wheel and click), signin-github,
#       signin-gitlab and signin-azure (stub sign-ins), signin-refused and pr-refused (no stub flag: refused), github-pr
#       (with the phase-10 issue, create PR, chip and refresh steps), github-seeded, gitlab-pr, gitlab-seeded,
#       bitbucket-pr, bbdc-pr and azure-pr (-HistqPrRun stub at delay 300 on the pr-stub-repo fixture made again),
#       avatars and avatars-gl (-HistqAvatarRun stub on fx-avatars since M9 task 13.5: the run needs its agent commits;
#       graded with check-avatars --m8), sync and toasts (phase 19's -HistqSyncProbe / -HistqToastProbe m6x), and
#       exit-m4's perf gates with -HistqGitHubStub YES -HistqAvatarMode real (perf-history, perf-blame, perf-recolour).
#       Then the real-click sessions (click-github, click-gitlab, click-bitbucket, click-avatars, click-menus), the real
#       GitHub check (a read-only gh pre-check of PR #2, the fresh device-flow sign-in on the persistent profile:
#       Disconnect, then Add Account, the user typing the code; pr-real, -HistqPrRun real:2 on its demo repo; a
#       read-only gh read-back), Cleanup (crash.log, processes and a token grep of the logs and probe files; every
#       Credential Manager record of the persistent profile id deleted and no Histq/ target left; the run's folders, the
#       persistent profile, the pr-stub fixture, the installed build and the phases' leftovers removed; sshd's state and
#       du; then the build output) and what is checked by hand. A results-dir that is empty, /, $HOME or holds a single
#       quote is refused (exit 2); its First line removes only this plan's file names.
#   windows/scripts/qa-data.sh exit-m8 <results-dir>
#       Checks the M8 exit run's files in <results-dir>, named <name>.json as exit-m8-plan names them: each must record
#       the planned fields (a pr file its mode, host and stubPageSeed, a sign-in file its kind, an avatars file its
#       kind, sync and toasts their name, a perf file its spec), then check-html (--interactive for html-interactive),
#       check-signin, check-pr, check-avatars --m8 (an M8 result, without M9 task 13.5's agent fields, is graded on
#       M8's checks; a newer one on all of them), check-sync, check-toasts, check-tool 160 / 100 and the recolour median
#       350 as exit-m4 does, and for the refused runs: refused, exit 2, ok not true and every request count 0; then
#       leak-grep over the whole folder. A folder holding any other file (but .DS_Store, a WARN) is refused, nothing
#       graded; a missing file is a FAIL. Prints each check's lines, PASS or FAIL per run and "exit-m8: PASS|FAIL, n
#       of m passed"; exits 1 on any FAIL, missing file or refused folder, 2 on bad arguments.
#   windows/scripts/qa-data.sh exit-m9-plan [results-dir]
#       Prints the M9 exit run for the Windows VM (default results-dir ~/Downloads/HistqQA-probes/m9/exit) on the build
#       vm-build.sh -Arch both -Test publishes: the First line, Setup (S1 the lock, S2 the VM's status, S3 du of
#       C:\HistqQA and C:\Build\Histq and the VM emptied of earlier M9 runs, S4 the build, S5 the fixtures made in one go
#       on the Mac (ai-fixture --canary --conflict: one canary.txt for fx-ai-canary, fx-ai-askai, fx-ai-conflict and
#       the m9-8 ... m9-12 runners; fx-avatars, the perf zips, pr-stub-repo) with a pairing line, S6 the copy, S7 the
#       copies checked, the build installed for the runners, the Histq/ credentials listed and SHA-256 of each copy, S8
#       the Mac's hashes), then every M9 probe run, each with its needs, a PowerShell line (its emptied state folder
#       C:\HistqQA\state\<name>; an AI run's folder zipped to C:\HistqQA\m9-exit-out\<name>.zip), a fetch line (an AI
#       run unzipped to <results-dir>/<name>/, another run's probe file to <results-dir>/<name>.json), a crash.log line
#       and its stand-alone grader line(s): gate V1 (m9-6-test, -save-key, -test-error with -HistqAIStub error,
#       -refused without the stub, -load-models interactive with phase 6's real clicks, -custom-key-origin and its
#       error mode; check-ai), gate V2 (m9-7-native, -text with the custom provider, -long, -scripted with
#       -HistqAIChatStop 40, and -stop, -tab, -window by real clicks on the slow answer; check-ai-chat --case), gate V3
#       and the senders of phases 9-12 (the runners' runs by their names m9-<n>-<check>, -text for -Text; check-ai and
#       check-ai-canary with each run's flags, check-ai --setting for the setting cards), phase 13 (m9-13-github-merged
#       graded --merged, the five hosts' PR stub runs, m9-13-avatars without --m8) and the M4 perf gates with the AI
#       bubble shown and no chat running (m9-14-perf-history, -blame, -recolour: exit-m8's rows plus the AI stub and
#       memory keys; tool-walk.json and editor-run.json record aiBubbleShown and aiChatGenerating). Then the real-click
#       sessions (click-explain, click-conflict, click-catch-up, click-ask-ai, click-settings, click-pr; each state
#       folder's ai.log, ai-bodies, ai-chat, Probes, Logs and settings zipped and fetched as <results-dir>/<name>/),
#       Cleanup (C1 crash.log, processes and a key and token grep; C2 no Histq/ target in Credential Manager, cmdkey's
#       own list checked first; C3 the run's folders, fixtures and installed build removed, sshd Stopped and Manual or
#       exit 1, both du lines; C4 the build output with diskUsedGB; C5 the lock, the incoming folder and the fetched
#       captures) and what is checked by hand. Every recursive delete it prints goes through Remove-QaTree (rd /s /q,
#       never into a junction or symlink); S7 writes the copies' hashes for S8's diff, and S5's pairing line refuses a
#       canary file that is not one HISTQ_CANARY_<32 hex> line. A results-dir that is empty, /, $HOME or holds a single
#       quote is refused (exit 2).
#   windows/scripts/qa-data.sh exit-m9 <results-dir> [--canary <file>] [--fixtures <dir>]
#       Grades the M9 exit run's results, named as exit-m9-plan names them: canary-pairing (the canary file, default
#       ~/Downloads/HistqQA-probes/m9/canary.txt, is in canary-private.txt of fx-ai-canary.zip, fx-ai-askai.zip and
#       fx-ai-conflict.zip in --fixtures, default ~/Downloads/HistqQA-data/m9-exit: the runs paired with that canary),
#       then one row per run: an AI run's folder must be the planned run (its ident: the probe's hook and options, a
#       chat's protocol, stop trigger and first tool row, a Setting card's setting) and hold no Logs/crash.log, then each
#       of its graders (check-ai with its flags, m9-6-load-models with --typed b, check-ai-chat --case, check-ai-canary
#       with its flags against the one canary file); each real-click session's folder no Logs/crash.log; a file run its
#       planned fields (as exit-m8's; the perf runs aiBubbleShown true and aiChatGenerating false), then check-pr
#       (--merged for m9-13-github-merged), check-avatars (without --m8) or exit-m4's perf gates (check-tool 160 / 100,
#       the recolour median 350); then canary-whole-run (check-ai-canary --whole-run over the folder, every AI run and
#       every real-click session: --click, click-pr --click-any) and leak-grep over the whole folder. A folder holding
#       any other entry (but .DS_Store, a WARN; an AI run or a real-click session as a file or a link, a file run as a
#       folder) is refused, nothing graded; a missing run or session is a FAIL. Prints each
#       check's lines, PASS or FAIL per row and "exit-m9: PASS|FAIL, n of m passed"; exits 1 on any FAIL, missing run
#       or refused folder, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-terminal-gate <dir>
#       Grades gate T1 from a -HistqTerminalSpike run (QaTerminalRun in windows/src/Histq.App/Debug/QaTerminalRun.cs):
#       <dir>/terminal-gate.json or <dir>/Probes/terminal-gate.json (or a file literally named
#       "Probes\terminal-gate.json" from a Windows zip). One PASS/FAIL row each: echoP95Ms <= 50, echoMedianMs <= 25,
#       firstPromptWarmMs <= 1500, firstPromptMs <= 3000, maxHostFrameGapMs <= 100, maxPageFrameGapMs <= 100,
#       catDoneMs <= 5000, echoSamples >= 200, nonOriginRequests == 0, droppedMessages == 0, crash false, and the
#       runner's own verdict (ok true, failedStep null or absent); a missing, negative or non-numeric value (a boolean
#       too) is a FAIL. INFO: the shell, the renderer, the run's ok, exit and failed step, catHostSentinelMs,
#       hostShellEchoMedianMs, hostShellEchoP95Ms, replayInputDropped, osc52, exitCode. Prints
#       "check-terminal-gate: PASS|FAIL"; exits 1 on any FAIL or a missing or unreadable file, 2 on bad arguments.
#   windows/scripts/qa-data.sh check-terminal <dir> --case <env|tab-close|window-close|remount|cat5mb-hidden|osc52|osc8|cat5mb|keys|new-tab|buttons|paste|settings>
#       Grades one -HistqTerminal <case> run (QaTerminalCaseRun in windows/src/Histq.App/Debug/QaTerminalRun.cs, gates
#       T2 and T3): <dir>/terminal-<case>.json or <dir>/Probes/terminal-<case>.json (or a file literally named
#       "Probes\terminal-<case>.json"). Every case: case equals --case, controlSeen true (the app saw the runner's seeded
#       variables), nonOriginRequests == 0, droppedMessages == 0, cspViolations == 0, crash false and the runner's own
#       verdict (ok true, failedStep null). Then the case's rows: env profileBound, profileIsSeeded, nameMatchesProfile,
#       shellSeesPath, absentMark, absentGitHelper, absentSshHelper and absentConfigPair true; tab-close secondTab and
#       window-close secondWindow true, then shellAliveBeforeClose, grandchildAliveBeforeClose and closed true,
#       shellGoneMs and grandchildGoneMs <= 2000; remount markerShownLive, evicted, shellSurvivedUnmount,
#       subscribedBeforeReady, markerReplayed and answeredAfterRemount true, inputBeforeReplayDone == 0,
#       replayInputDropped >= 1 (an answer of the replayed page to a query in the replayed output, dropped: not the
#       fixture's ESC[6n, which conhost answers itself; dsrInRing INFO); cat5mb-hidden secondTab, switchedBeforeEnd,
#       hiddenUntilSentinel and sentinelDrawnAfterShow true, pausedAfterHide false, ringSentinelMs <= 10000,
#       pausesWhileHidden == 0; osc52 clipboardSet and clipboardUnchanged true, osc52Hits >= 1 (xterm's handler reached
#       and refusing, the page not focused; the case clears the system clipboard at its end, QA machines only); osc8
#       linksFound == 3, linksRecorded == 1, webLinkRecorded true, browserLaunched == 0 (record-only never launches:
#       this row only shows the mode held, the two before it carry the check); cat5mb catDoneMs <= 5000, maxHostFrameGapMs <= 100,
#       maxPageFrameGapMs <= 100 (task 4.4:) keys secondTab, graphFocusedBefore, shownByRootKey, terminalFocused,
#       textareaActive, hiddenByTerminalKey, focusBackToGraph, reopenedByRootKey, terminalFocusedAfterReopen,
#       ctrlWToShell, ctrlTToShell, ctrlNToShell, tabsUnchanged, windowsUnchanged and tabSwitched true,
#       toggleShortcuts, stateChangesOnKey and nextTabShortcuts == 1, editorChecked a boolean (true: editorFocused and
#       editorToggled true; false: INFO, the repo had no root-level file to edit); new-tab settingOn, openedTabFound,
#       openedShown, openedPending, openedNoShell, placeholderMounted, restoredShowNone and startedFromPlaceholder true,
#       restoredTabs >= 1; buttons buttonEnabledOnRepo, menuShowWhenHidden, checkedWhenPending, menuShowWhenPending,
#       buttonShows, checkedFollowsShow, menuHideWhenStarted, menuHides, uncheckedAfterMenuHide, menuShowAfterHide,
#       menuShows, checkedAfterMenuShow, buttonHides, buttonDisabledOnWelcome and menuDisabledOnWelcome true,
#       buttonClicks and menuClicks == 2; paste clipboardCleared, syntheticPastePrevented, syntheticDropPrevented,
#       clipboardSet, pasteInputFiltered and ringHasFiltered true, pasteInputInjected and ringHasEscForm false,
#       syntheticInputBytes == 0, syntheticPasteRequests and hostPasteRequests == 1; (task 5.4:) settings
#       paneSameFrame (Terminal selected, its page or the skeleton, at the open call's first frame), fontReached,
#       sizeReached, gridResizedWithSize, cursorReached, boldReached, optionsKept, samePid and sameView true,
#       openToPaneFrameMs a number, fontCount >= 1. A missing, null, negative or wrongly typed value is a FAIL (a
#       boolean row needs JSON true or false). INFO: shell, shellChoice, controlParts, views, steps, dsrInRing,
#       osc52InRing, renderer, columns, rows, hostFrames, pageFrames, pasteBracketed, selectedInCall,
#       openToFirstFrameMs, paneAtFirstFrame, fontsAtPaneFrame, rowsAtPaneFrame (INFO since M11 task 5.2: the pane
#       reads its preferences off the UI thread behind its skeleton, so its rows may show a frame later). Prints
#       "check-terminal: PASS|FAIL"; exits 1 on any FAIL or a missing or unreadable file, 2 on bad arguments.
#       The VM run (task 3.5): a QA build (Debug; cat5mb on a -Configuration Release build with -HistqTerminalShell cmd,
#       as T1); a fresh fixture repo unzipped under C:\HistqQA\m10\<case>\ with the terminal-*.txt files of "fixtures"
#       copied beside it (its parent); a fresh state folder C:\HistqQA\state\m10-3-<case> holding preferences.json
#       {"autoFetchMinutes":0} and profiles.json with one default profile whose identity name is
#       "Histq QA M10 Terminal" (signing none, ssh agent, defaultProfileID its id, so the new tab binds it); Histq
#       launched (vm-install.ps1 -Wait) from a PowerShell that first sets HISTQ_QA_ENV_MARK=1, GIT_ASKPASS and
#       SSH_ASKPASS (any non-empty path), GIT_CONFIG_COUNT=1, GIT_CONFIG_KEY_0=histq.qamark and GIT_CONFIG_VALUE_0=1,
#       with -HistqStateDir <state> -HistqOpen <repo> -HistqTerminal <case> [-HistqTerminalShell cmd|powershell|pwsh].
#       Exit 0 PASS, 1 FAIL, 2 refused, 3 watchdog. Fetch <state>\Probes, grade it here and run leak-grep on it.
#       Task 4.4's cases run the same way (state C:\HistqQA\state\m10-4-<case>, same env seeding and profile):
#       keys and buttons with -HistqTerminalShell cmd; paste with -HistqTerminalShell cmd (required: the case refuses
#       another shell) and nothing else touching the clipboard; new-tab with preferences.json
#       {"autoFetchMinutes":0,"terminalOpenWithNewTab":true} and a session.json in the state folder restoring one
#       window with a second fixture repo (another folder than -HistqOpen's, e.g. C:\HistqQA\m10\new-tab\restored\<repo>):
#       {"version":1,"windows":[{"x":80,"y":80,"width":1400,"height":900,"group":0,"tabIndex":0,
#       "isSelectedInGroup":true,"tabs":[{"path":"<restored repo>"}],"selectedTab":0}]} (a window without group,
#       tabIndex or isSelectedInGroup is dropped whole); -HistqOpen <repo> then opens a new tab beside it.
#       Task 5.4's settings case runs the same way (state C:\HistqQA\state\m10-5-settings, same env seeding and
#       profile, -HistqTerminalShell cmd); its Settings window opens over the main window.
#   windows/scripts/qa-data.sh check-layout <dir> [--baseline <dir>]
#       Grades -HistqLayoutProbe <case> runs (QaLayoutRun in windows/src/Histq.App/Debug/QaLayoutRun.cs, M11 gate L1):
#       every layout-<case>.json in <dir> or <dir>/Probes (or a file literally named "Probes\layout-<case>.json").
#       Per file: a readable JSON object, case equals the file's label, the runner's verdict (ok true, failedStep
#       null), actualClientSize equals requestedClientSize (both {w, h} in effective pixels), and each state's areas
#       present as {x, y, w, h} with a positive size: graph sidebar, graph, detail; files sidebar, graph, detail,
#       fileList; diff sidebar, detail, diff, fileList; terminal sidebar, graph, detail, terminal; hostedPr sidebar,
#       hostedPr; conflict sidebar, detail, conflictEditor. With --baseline, the baseline folder's file of the same case
#       must exist with the same requested size, and in every state each of the eight areas (sidebar, graph, detail,
#       diff, conflictEditor, hostedPr, terminal, fileList) is absent in both or has the same rect (+-0 epx). INFO: exit,
#       failedStep, error, refusal, steps, workArea, dpiScale. Prints "check-layout: PASS|FAIL"; exits 1 on any FAIL or
#       when no file is found, 2 on bad arguments.
#       The VM run (task 1.6): a QA build; fresh fx-ops and fx-conflicts copies; a fresh state folder with
#       preferences.json {"autoFetchMinutes":0}; Histq launched with -HistqStateDir <state> -HistqOpen <fx-ops>
#       -HistqLayoutConflicts <fx-conflicts> -HistqGitHubStub YES -HistqLayoutProbe classic-1100x700
#       -HistqClientSize 1100,700 (again with classic-1440x900 and 1440,900, or the largest size the work area holds,
#       at least 1336 wide). Exit 0 PASS, 1 FAIL, 2 refused, 3 watchdog. Fetch <state>\Probes, grade it here.
#   windows/scripts/qa-data.sh check-layout <dir> --matrix [--baseline <dir>]
#       Gate L1's matrix (task 2.4): runs with -HistqLayoutPreset <classic|stacked|columns|focus> (JSON preset; none
#       reads as classic) and -HistqLayoutHide <sidebar|detail> (showSidebar / showDetail false). A classic run with
#       both side panels shown is graded exactly as above (and against --baseline when given). Every other run, after
#       the same file rows (readable, case, verdict, client size): every state measured with its own area present
#       (graph and files: graph; diff: diff; terminal: terminal; hostedPr: hostedPr; conflict: conflictEditor); a
#       hidden side panel (Focus hides both) null in every state; stacked: graph present in every state, and in diff,
#       conflict and hostedPr the pane's rect is below the graph's (y >= graph bottom) inside the graph's x-range;
#       columns: in diff the graph present and the diff right of the detail (x >= detail right); focus: graph wider in
#       graph and diff wider in diff than a classic run of the same requested size in <dir> or the baseline (FAIL
#       when none). Every run (classic too): tabSwitch present, its preset equal to the run's and its eight areas
#       equal before and after (+-0 epx). persist-1 (the first launch): INFO, and persist-2 must be in <dir>; a
#       persist-<n> case (n >= 2): presetAtStart equals persist-<n-1>'s presetAtEnd (else its preset), which is in <dir>
#       and is not classic (a fresh state reads classic). A focus run: focusReturnedTo equals presetBeforeFocus (INFO when that is classic, which Focus also
#       falls back to). INFO: presetAtStart, stackedSplit, columnsWidths, presetAtEnd.
#       The VM runs: as above, adding -HistqLayoutPreset <preset> (cases like stacked-1440x800; columns only at a size
#       of at least 1336 wide, or Columns grows the window and the size row fails); focus in a state folder a stacked
#       run left (else memory and Focus's classic fallback look the same); persist-1 -HistqLayoutPreset stacked on a
#       fresh state folder, then persist-2 -HistqLayoutPreset stacked relaunched on that same folder and the same
#       fixture copies (its session restores them). One --baseline folder holds both classic sizes' files.
#   windows/scripts/qa-data.sh check-shortcuts <dir>
#       Grades a -HistqShortcutProbe YES run (QaShortcutRun in windows/src/Histq.App/Debug/QaShortcutRun.cs, M11 gate
#       K1): shortcuts.json in <dir> or <dir>/Probes (or a file literally named "Probes\shortcuts.json"). PASS needs a
#       readable JSON object, not refused, the runner's verdict (ok true, failedStep null), overridesAtStart and
#       overridesAtEnd 0, and every row below as expected (the expectations live here, not in the probe). commands:
#       every default key of every shown command (the catalog's defaults in KeyBindings.cs, listed here) exactly once
#       and no other row: Global keys resolved at the root to their own id (100 %; createBranch and openInTerminal also
#       carry pending true and are graded INFO-PASS "resolved, handler pending", re-checked as executed at the M11 exit;
#       commandPalette and fileHistory run since M11 phase 6, keyboardShortcuts since phase 7; pending on any other row
#       fails),
#       the Commit group to its id with the WIP panel shown (wip) and to null at the root, Table and In Context keys to
#       null at the root.
#       fixedKeys (root): Ctrl+Z undo, Ctrl+Y and Ctrl+Shift+Z redo, Ctrl+Q exit, F10 appMenu, Shift+F10 null.
#       terminal: M10's app-kept keys (Ctrl+`, Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+Shift+N/T/W, Ctrl+, and Ctrl+1..9) to
#       their command, Ctrl+W, Ctrl+C, Ctrl+T, Ctrl+Z and F10 to null. text: Ctrl+Alt+F, Ctrl+Alt+J and Ctrl+Z null,
#       Ctrl+F find, Ctrl+S save. override: New Tab set to Ctrl+Shift+K (no refusal, no conflict), then Ctrl+Shift+K
#       newTab, Ctrl+T and Ctrl+N null, the store's and the File menu's text Ctrl+Shift+K; after the reset Ctrl+Shift+K
#       null, Ctrl+T and Ctrl+N newTab, both texts Ctrl+T. paneOverride (M11 task 7.1): Settings opened on Keyboard
#       Shortcuts (opened true), Ctrl+Shift+K given to New Tab's first cap through the pane's recorder path (combo
#       Ctrl+Shift+K, recorded true), then the store's, the File menu's and the pane's first cap's text Ctrl+Shift+K
#       with the reset arrow shown; after the row's reset arrow all three Ctrl+T, no reset arrow.
#       conflict: Ctrl+C refused with a reason, Ctrl+O reported as
#       open's. executed (run for real through the dispatcher, no key event): Ctrl+Tab nextTab with the shown tab
#       0 -> 1, Ctrl+1 tab1 with 1 -> 0, layoutStacked with the preset another -> stacked. A missing or empty section
#       fails. INFO: unbound (the commands with no default key), steps. Prints every row, then
#       "check-shortcuts: PASS|FAIL"; exits 1 on any FAIL or a missing or unreadable file, 2 on bad arguments.
#       The VM run (task 3.4): a QA build; a fresh state folder with preferences.json {"autoFetchMinutes":0}; Histq
#       launched with -HistqStateDir <state> -HistqShortcutProbe YES (no repo needed: the run opens a second, Welcome
#       tab). Exit 0 PASS, 1 FAIL, 2 refused, 3 watchdog. Fetch <state>\Probes, grade it here.
#   windows/scripts/qa-data.sh check-prefs-live <dir>
#       Grades a -HistqPrefsProbe <key>=<value>[;...] run (QaPrefsRun in windows/src/Histq.App/Debug/QaFlags.cs, M11
#       task 4.5; phases 5 and 15 reuse it): prefs-live.json in <dir> or <dir>/Probes (or a file literally named
#       "Probes\prefs-live.json"). PASS needs a readable JSON object, not refused, ok true with failedStep null, a
#       non-empty keysAsked, every asked key in keysApplied, and for each asked key two rows: its asked value (asked) a
#       string other than the value observed before the change (before: else nothing changed live) and equal to the
#       value observed after it (observed, read from the live UI; null when nothing showed it); for textSize also graphFontSize 12 / 13 / 15 and, when given, fileRowHeight 26 / 26 / 28 for small /
#       regular / large. Then no exception and crashLogGrew false. INFO: wipShown, cardBorderAlpha, steps. Prints every
#       row, then "check-prefs-live: PASS|FAIL"; exits 1 on any FAIL or a missing or unreadable file, 2 on bad
#       arguments. The probe takes only the keys it can observe (textSize, cardBorders, commitBoxPosition,
#       stagedPosition, showFileSizes; later phases add theirs), each once, and refuses any other. The VM run (task
#       4.5): a QA build, a fresh state folder with preferences.json {"autoFetchMinutes":0} and a fresh fx-ops copy,
#       Histq launched with -HistqStateDir <state> -HistqOpen <fx-ops> -HistqPrefsProbe textSize=large;cardBorders=false
#       (one setting or several), each asked with a value other than the seeded one (e.g. showFileSizes=false with the
#       default, or seed false and ask true). Exit 0 PASS, 1 FAIL, 2 refused, 3 watchdog. Fetch <state>\Probes, grade
#       it here. The probe selects the WIP row itself before the change when the repo has one. The WIP panel's keys
#       (commitBoxPosition, stagedPosition, showFileSizes) need a copy with an unstaged file that is not deleted (e.g.
#       an edited tracked file) and a staged file (so the commit box and the Staged card show); with no WIP row
#       (wipShown false) their observed values are null and their rows FAIL.
#   windows/scripts/qa-data.sh check-settings <dir>
#       Grades a -HistqSettingsProbe reveal-all run (QaSettingsRun in windows/src/Histq.App/Debug/QaSettingsRun.cs, M11
#       task 5.4): settings-reveal.json in <dir> or <dir>/Probes (or a file literally named
#       "Probes\settings-reveal.json"). PASS needs a readable JSON object, not refused, ok true with failedStep null, total >= 1 equal to the rows
#       listed, and missing 0 (every row with a reveal id tagged by its pane), notListed 0 (each row's result listed
#       for its title), notSwitched 0 (the pane switched in the click's call) and notInView 0 (every shown row inside
#       its page's viewport once revealed), notRevealed 0 (every listed row that is not hidden had its page and its
#       reveal answer within the wait, landing on the row); each count an integer, re-derived here from the rows.
#       INFO: noRowId (rows without a reveal id), hidden (rows the state hides, e.g. another AI provider's, whose reveal
#       answered at the group or page level, listed), maxPaneMs, maxRevealMs, the slowest
#       rows, steps. Prints every row, then "check-settings: PASS|FAIL"; exits 1 on any FAIL or a missing or unreadable
#       file, 2 on bad arguments. The VM run (task 5.4): a QA build, a fresh state folder with preferences.json
#       {"autoFetchMinutes":0}, Histq launched with -HistqStateDir <state> -HistqSettingsProbe reveal-all (no repo
#       needed). Exit 0 when every step ran, 1 otherwise, 2 refused, 3 watchdog. Fetch <state>\Probes, grade it here.
#   windows/scripts/qa-data.sh check-palette <dir>
#       Grades a -HistqPaletteProbe run (QaPaletteRun in windows/src/Histq.App/Debug/QaPaletteRun.cs, M11 gate P1):
#       the palette-<case>.json in <dir> or <dir>/Probes (or a file literally named "Probes\palette-<case>.json"),
#       exactly one of open, type, file-search and file-filter (M11 phase 9's filter-50k gate). PASS needs a readable JSON object, not refused, ok true with
#       failedStep null, and per case: open, at least one opening, each with rows >= 1 and its first row realized in the
#       opening frame (realizedFrame 0 or 1: the CompositionTarget.Rendering events between the call and the row's
#       container getting its content) and its rows drawn as rows (firstRowTitle, the first row's title element's text
#       in the realized containers' visual trees, non-empty and no type name; typeNameShown, any container drawing
#       "PaletteItem {" or "Histq.App.", false; a missing field FAILs); type, its opening as open's, the whole snapshot's rows >= the probe's branch
#       count and >= 500, and one key per character of "checkout b0123", each with its rank in (fresh true) and the
#       largest frame gap (the UI thread's hold) under 100 ms (the Mac's main-thread stall threshold,
#       docs/plans/2026-12-14-main-thread-stalls/results.md), the last key's rank with rows >= 1, and the typed rows
#       drawn as rows (top-level firstRowTitle and typeNameShown, as an opening's); file-search, files >= 1, and one
#       key per character of "mod12 file07" graded as type's; file-filter, files >= 1 (HEAD's Files card: 50,000 on
#       fx-many-files) and one key per character of "mod12 file07" typed into its filter, graded as type's (a key's
#       rank in: the list's rows made again, off the UI thread). maxKeyGapMs is re-derived here from the
#       keys. INFO: each opening's callMs, realizedMs and maxGapMs, the snapshot's ms, each key's callMs and rankMs,
#       the file search's placeholder placed in the opening's call (it shows only once something is typed) and load
#       ms, steps. Prints each check, then "check-palette:
#       PASS|FAIL"; exits 1 on any FAIL or a missing or unreadable file, 2 on bad arguments. The VM run: a QA build, a
#       fresh state folder with preferences.json {"autoFetchMinutes":0}, a fresh fixture copy (index refreshed), Histq
#       launched with -HistqStateDir <state> -HistqPaletteProbe open (-HistqOpen <fx-many-refs copy> or none), type
#       (-HistqOpen <fx-many-refs copy>), file-search or file-filter (-HistqOpen <fx-many-files copy>). Exit 0 when
#       every step ran, 1 otherwise, 2 refused, 3 watchdog. Fetch <state>\Probes, grade it here.
#   windows/scripts/qa-data.sh check-diff <dir>
#       Grades a -HistqDiffProbe run (QaDiffRun in windows/src/Histq.App/Debug/QaDiffRun.cs, M11 gate D1): the
#       diff-<case>.json in <dir> or <dir>/Probes (or a file literally named "Probes\diff-<case>.json"), exactly one of
#       reload, new-file, comment-box and nonascii-10k. PASS needs a readable JSON object, not refused, ok true with
#       failedStep null, the rows drawn (firstDrawnText, the first drawn row's text after the case's action, non-empty),
#       and per case: reload, the lines scrolled first (before.offset > 0), read again (reloaded true), the same top row
#       and its top within 1 epx (before.top vs after.top); new-file, the first file scrolled (before.offset > 0), the
#       other file longer than the viewport (rows > viewportRows) and shown at its top (after.row 0, after.offset 0);
#       comment-box, the lines scrolled (before.offset > 0), the box opened (boxOpened true) at or below the top row
#       (boxRow >= before.row), each row from the top one to the box's (rowTops, at least one) within 1 epx of where
#       it was, the same top row and the offset within 1 epx; nonascii-10k, Wrap Lines on (wraps true), rows >= 10,000,
#       wrappedRows > 0, guessedTexts > 0 and measuredTexts > 0 (rows measured off the UI thread), and no UI frame gap
#       of 100 ms or more from the click until 300 ms after the measuring ended (maxGapMs < 100). INFO: the mode, the
#       places, shownMs, measuredMs, frames, steps. Prints each check, then "check-diff: PASS|FAIL"; exits 1 on any FAIL
#       or a missing or unreadable file, 2 on bad arguments. The VM run: a QA build, a fresh state folder with
#       preferences.json {"autoFetchMinutes":0}, a fresh fixture copy (index refreshed), Histq launched with
#       -HistqStateDir <state> -HistqDiffProbe reload|new-file|nonascii-10k -HistqOpen <fx-diff-nonascii copy>, or
#       -HistqStateDir <state> -HistqGitHubStub YES -HistqOpen <pr-stub-repo copy> -HistqDiffProbe comment-box. Exit 0
#       when every step ran, 1 otherwise, 2 refused, 3 watchdog. Fetch <state>\Probes, grade it here.
#   windows/scripts/qa-data.sh check-graph <dir> [--worktree <folder>]
#       Grades a -HistqGraphProbe drop run (QaGraphRun in windows/src/Histq.App/Debug/QaGraphRun.cs, M11 task 11.3): the
#       graph-drop.json in <dir> or <dir>/Probes (or a file literally named "Probes\graph-drop.json"): the drop menu a
#       branch badge dropped on another opens (RefMenus.Drop; RepoMenus.drop, GraphMenus.swift 1230-1275 at d4ecc67),
#       built for each source>target pair of fx-ops. PASS needs a readable JSON object, case drop, not refused, ok true
#       with failedStep null, the checked-out branch main, and exactly the probe's eight pairs (a missing or an extra
#       pair FAILs), each with the entries this grader holds from the Mac's rule, in order: onto a local branch "Merge
#       <source> into <target>" (a submenu of exactly Fast-forward if possible, Fast-forward only, Always create a merge
#       commit (no fast-forward)), from a local branch "Rebase <source> onto <target>", onto a local branch
#       "Fast-forward <target> to <source>", then one Create Pull Request entry ("Create ... into <target>…" or "Push ...
#       and Create ... into <target>…", enabled or not: fx-ops has no connected host) after one separator (none when it
#       is the only entry); every merge, rebase and fast-forward entry enabled; no menu at all for the same ref
#       (local:main>local:main), a tag (tag:pick-stops) or a ref the repo lacks (local:qa-no-such-branch). Without
#       --worktree no entry reads "Runs in worktree"; with --worktree <folder> (a copy whose ff-target is checked out in
#       the linked worktree <folder>: the probe lists it) the merge into and the fast-forward of ff-target carry the
#       tooltip "Runs in worktree <folder>" and the others none. INFO: the worktrees, steps. Prints each check, then
#       "check-graph: PASS|FAIL"; exits 1 on any FAIL or a missing or unreadable file, 2 on bad arguments. The VM run:
#       a QA build, a fresh state folder with preferences.json {"autoFetchMinutes":0}, a fresh fx-ops copy (index
#       refreshed), Histq launched with -HistqStateDir <state> -HistqOpen <fx-ops copy> -HistqGraphProbe drop; for the
#       worktree run first & $g -C <copy> worktree add -q <copy>-wt ff-target, then the same launch, graded with
#       --worktree <leaf of <copy>-wt>. Exit 0 when every pair was built, 1 otherwise, 2 refused, 3 watchdog. Fetch
#       <state>\Probes, grade it here.
#   windows/scripts/qa-data.sh exit-m10-plan [results-dir]
#       Prints the M10 exit run for the Windows VM (default results-dir ~/Downloads/HistqQA-probes/m10/exit): the First
#       line, Setup (S1 the lock, S2 the VM's status, S3 du of C:\HistqQA and C:\Build\Histq, the Histq processes
#       started from C:\HistqQA\builds stopped (never another Histq in the VM) and the VM emptied of earlier M10 runs, a
#       terminal WebView2 profile under %LOCALAPPDATA%\Histq\WebView2-Terminal only printed (outside C:\HistqQA; no run
#       makes one: -HistqTerminalOpen, as the other terminal flags, needs -HistqStateDir), S4 the fixtures made in one
#       go on the Mac (fixtures ops: fx-ops.zip and the terminal-*.txt files; ai-fixture --canary: fx-ai-canary.zip and m9-12-canary.ps1 with one canary.txt; perf-fixtures; exit-m10-script:
#       the runner m10-run.ps1) with a pairing line, S5 the copy, S6 the copies checked, the Histq/ credentials listed
#       (cmdkey's own list checked first) and SHA-256 of each copy, S7 the Mac's hashes), then the Debug block (D1
#       vm-build.sh -Arch both -Test, D2 the install, every -HistqTerminal case with the shell phases 3-5 used: env on
#       the login shell and on cmd, tab-close, window-close and cat5mb-hidden on the login shell, remount, osc52, osc8,
#       keys, buttons, paste and settings on cmd, new-tab on the login shell; the four Terminal setting card runs of
#       m9-12-canary.ps1), the real-click session on the Debug build with its helper lines (children, left, clipboard)
#       and its list (the task 4.4 checklist above check_terminal(), read from this file, plus phase 6's items), then
#       the Release block (R1 vm-build.sh -Configuration Release, R2 the install, -HistqTerminalSpike three times on
#       cmd (gate T1), once on the login shell (INFO, exit 1 expected), the drawer's cat5mb on cmd, exit-m9's M4 perf
#       runs with -HistqTerminalOpen YES, and m10-webview2: the terminal WebView2 environment's working set with the
#       drawer open and its shell idle). Each run: its needs, a PowerShell line (the runner, or m9-12-canary.ps1 with
#       its state folder zipped), a fetch line (C:\HistqQA\m10\out\<name>.zip unzipped as <results-dir>/<name>/), a
#       crash.log line and its stand-alone grader line. Then Cleanup (C1 crash.log, processes and a key and token grep;
#       C2 no Histq/ target in Credential Manager, cmdkey's own list checked first; C3 the Histq processes started from
#       C:\HistqQA\builds stopped, the runs' folders, fixtures and installed build removed, a %LOCALAPPDATA% terminal
#       profile printed again (not removed, not graded: compare its time with S3's line), sshd Stopped and Manual or
#       exit 1, both du lines; C4 the build output with diskUsedGB; C5 the lock, the incoming folder, the fetched captures and the Mac's
#       ~/Downloads/HistqQA-data/m10-* folders) and what is checked by hand. Every recursive delete goes through
#       Remove-QaTree (rd /s /q, never into a junction). A results-dir that is empty, /, $HOME or holds a single quote
#       is refused (exit 2).
#   windows/scripts/qa-data.sh exit-m10-script
#       Prints the M10 exit run's runner (PowerShell 5, ASCII), copied to C:\HistqQA\data\m10-run.ps1 and run as
#       powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\HistqQA\data\m10-run.ps1 -Name <run> for every
#       exit-m10-plan run but the setting cards: a fresh fx-ops copy (a perf run's fx-<fixture> copy) under
#       C:\HistqQA\m10\<name> with the terminal-*.txt files beside the repo, the index refreshed, a fresh state folder
#       C:\HistqQA\state\<name> (a case: preferences.json with auto-fetch off, new-tab's terminalOpenWithNewTab and
#       session.json, profiles.json with the default profile "Histq QA M10 Terminal", then the positive control's
#       HISTQ_QA_ENV_MARK, GIT_ASKPASS, SSH_ASKPASS and GIT_CONFIG_COUNT=1 histq.qamark=1 in the environment), the
#       installed C:\HistqQA\builds\arm64\Histq.exe run with -Wait (m10-webview2: in the background with
#       -HistqTerminalOpen YES, Probes\terminal-webview2.json written from the msedgewebview2.exe processes of
#       <state>\WebView2-Terminal once terminal-open.json is ok, then the window closed), Probes and Logs zipped to
#       C:\HistqQA\m10\out\<name>.zip, exit with Histq's code.
#   windows/scripts/qa-data.sh exit-m10 <results-dir> [--canary <file>] [--fixtures <dir>]
#       Grades the M10 exit run's results, named as exit-m10-plan names them (each a folder): canary-pairing (the canary
#       file, default ~/Downloads/HistqQA-probes/m9/canary.txt, is in fx-ai-canary.zip's canary-private.txt in
#       --fixtures, default ~/Downloads/HistqQA-data/m10-exit), then one row per run: no Logs/crash.log; a case its
#       shell (cmd: cmd.exe; login: powershell.exe or pwsh.exe) and check-terminal --case; a gate run its shell (cmd)
#       and check-terminal-gate; m10-gate-login (INFO) the login shell, no failed step, no crash, 0 non-origin requests
#       and dropped messages, its T1 numbers printed (its verdict not graded); a setting card as exit-m9 grades it (its
#       ident, check-ai --setting <id>, check-ai-canary); a perf run terminal-open.json ok on the login shell, the
#       planned fields (aiBubbleShown true, aiChatGenerating false, terminalOpen and terminalStillOpen true) and
#       exit-m4's gates (check-tool 160 / 100, the recolour median 350); m10-webview2 terminal-open.json ok, at least
#       one process and a working set (INFO: its MB); then canary-whole-run (check-ai-canary --whole-run over the folder,
#       the four card runs named) and leak-grep over the whole folder. A folder holding any other entry (but .DS_Store,
#       a WARN), a file or a link, is refused, nothing graded; a missing run is a FAIL. Prints each check's lines, PASS
#       or FAIL per row and "exit-m10: PASS|FAIL, n of m passed"; exits 1 on any FAIL, missing run or refused folder, 2
#       on bad arguments.
set -euo pipefail

die() { echo "qa-data: $*" >&2; exit 1; }
usage() {
  echo "usage: qa-data.sh fixtures [out] [name...] | perf-fixtures [out] | check-tool <tool-walk.json> <limitMs>" \
    "| check-conflict <conflict-run.json> <limitMs> | check-conflict-writes <conflict-run.json> [--chooser <kind>]" \
    "| check-rebase <rebase-run.json> | check-activity <activity-log.json> [--secret <text>]... <title>..." \
    "| check-longline <long-line.json> <conflict-run.json> <limitMs>" \
    "| check-ssh <ssh.json> [<ssh-connect.json>] | check-oprun <op-run.json> [--selection] | remote-ssh" \
    "| check-fetch <op-run.json> [--remote <name>] [--pruned <branch>] [--tag <tag>] [--expect-error <step>=<Type>]..." \
    "| check-autofetch <autofetch.json> [--pulled <ref> <hash>] [--pruned <ref>] [--rescheduled <prefValue>] [--stopped]" \
    "| check-hints <op-run.json> [--expect <step>=<kind>[,trust]]... | check-trust <trust-host.json> [--trusted|--refused <kind>]" \
    "| check-push <push.json> | check-signin <signin.json> | check-ai <probe-dir> [--typed <query>] [--setting <id>]" \
    "| ai-fixture [--canary [--conflict]] <dir> | check-ai-chat <probe-dir> --case <native|text|long|stop|scripted|tab|window|refused>" \
    "| check-ai-canary <probe-dir> <canary-file> [--expect-calls <n> | --expect-no-send | --expect-redacted]" \
    "| check-ai-canary --whole-run <results-dir> <canary-file> [<run-folder>...] [--click|--click-any <run-folder>]..." \
    "| check-avatars <avatars.json> [--m8] | check-pr <pr.json> [--merged] | leak-grep <file|dir>... | persist-profile" \
    "| pr-stub-repo" \
    "| check-sync <sync.json> <name> | check-toasts <toasts.json> | check-html <html-run.json> [--interactive]" \
    "| check-terminal-gate <dir> | check-terminal <dir> --case <case> | check-layout <dir> [--baseline <dir>] [--matrix]" \
    "| check-shortcuts <dir> | check-prefs-live <dir> | check-settings <dir> | check-palette <dir> | check-diff <dir>" \
    "| check-graph <dir> [--worktree <folder>]" \
    "| check-rows <fixture> <rows.json> | check-scroll <scroll.json|diffscroll.json> | dump <n> [out]" \
    "| check <spike.json> [n] | exit-m4 <results-dir> | exit-m4-plan [results-dir]" \
    "| exit-m5 <results-dir> | exit-m5-plan [results-dir] | exit-m6 <results-dir> | exit-m6-plan [results-dir]" \
    "| exit-m7 <results-dir> | exit-m7-plan [results-dir] | exit-m7-script | exit-m8 <results-dir> | exit-m8-plan [results-dir]" \
    "| exit-m9 <results-dir> [--canary <file>] [--fixtures <dir>] | exit-m9-plan [results-dir]" \
    "| exit-m10 <results-dir> [--canary <file>] [--fixtures <dir>] | exit-m10-plan [results-dir] | exit-m10-script" >&2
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

# The leak grep's patterns, one "<name> <Python regex>" per line (a name holds no space), handed to the checkers as
# QA_LEAK_PATTERNS (check-activity, check-signin, check-pr, check-ai, leak-grep). A hit is reported by its name only, never its text.
# Bearer needs a token character after it, so the redactor's "Bearer [redacted]" is no hit; refresh_token is matched
# bare (no probe file or log has a reason to name it); histq_stub_fake_token is the GitHub stub's token (GitHubStub.Token);
# jwt is a JWT's header and dot (Azure DevOps tokens), ATBB a Bitbucket app password. The AI key shapes (M9): sk- and
# xai- only where no letter or digit comes before, or after a JSON escape such as \n or \u0022 or a percent escape
# such as %3D (so "disk-cache-..." or "task-..." in a branch name is no hit, but a key at a line start inside an
# escaped JSON string, or after "key%3D" in a URL-encoded body, is), sk-ant-
# bare, AIza with Google's 35-character tail (30 or more here), and histq_ai_stub_fake_key, the AI stub's key
# (AIStub.FakeKey).
leak_patterns='ghp_ (?i)ghp_[A-Za-z0-9]{8,}
gho_ (?i)gho_[A-Za-z0-9]{8,}
ghu_ (?i)ghu_[A-Za-z0-9]{8,}
ghs_ (?i)ghs_[A-Za-z0-9]{8,}
ghr_ (?i)ghr_[A-Za-z0-9]{8,}
github_pat_ (?i)github_pat_
glpat- (?i)glpat-
x-access-token (?i)x-access-token
Bearer \bBearer\s+[A-Za-z0-9._~+/=-]
refresh_token (?i)refresh_token
histq_stub_fake_token histq_stub_fake_token
jwt eyJ[A-Za-z0-9_-]{10,}\.
ATBB ATBB[A-Za-z0-9_=-]{8,}
sk- (?:(?<![A-Za-z0-9])|(?<=\\[nrtbf])|(?<=\\u[0-9A-Fa-f]{4})|(?<=%[0-9A-Fa-f]{2}))sk-[A-Za-z0-9_-]{16,}
sk-ant- sk-ant-
xai- (?:(?<![A-Za-z0-9])|(?<=\\[nrtbf])|(?<=\\u[0-9A-Fa-f]{4})|(?<=%[0-9A-Fa-f]{2}))xai-[A-Za-z0-9]{16,}
AIza AIza[0-9A-Za-z_-]{30,}
histq_ai_stub_fake_key histq_ai_stub_fake_key'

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
  local all="graph big-200k diff images wip limits endings stash ops conflicts avatars diff-nonascii submodules" names="" name
  for name in "$@"; do
    name="${name#fx-}"
    name="${name%.zip}"
    has_word "$name" "$all terminal" || die "unknown fixture '$name' (graph, big-200k, diff, images, wip, limits, endings, stash, ops, conflicts, avatars, diff-nonascii, submodules or terminal)"
    names="$names $name"
  done
  [ -n "$names" ] || names="$all"
  mkdir -p "$out"
  terminal_fixture "$out/terminal-5mb.txt"
  terminal_escape_fixtures "$out"
  qa_tmp="$(mktemp -d "${TMPDIR:-/tmp}/histq-qa-fixtures.XXXXXX")"
  if has_word big-200k "$names"; then
    "$repo_root/scripts/make-fixtures.sh" "$qa_tmp/fx" --big 200000 --portable >/dev/null
    mv "$qa_tmp/fx/big" "$qa_tmp/fx/big-200k"
  elif has_word graph "$names" || has_word avatars "$names"; then
    "$repo_root/scripts/make-fixtures.sh" "$qa_tmp/fx" --portable >/dev/null
  fi
  if has_word graph "$names" || has_word avatars "$names"; then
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
  if has_word conflicts "$names"; then conflicts_fixture "$qa_tmp/fx/conflicts"; fi
  if has_word avatars "$names"; then avatars_fixture "$qa_tmp/fx/graph" "$qa_tmp/fx/avatars"; fi
  if has_word diff-nonascii "$names"; then diff_nonascii_fixture "$qa_tmp/fx/diff-nonascii"; fi
  if has_word submodules "$names"; then submodules_fixture "$qa_tmp/fx/submodules"; fi
  for name in $all; do
    if has_word "$name" "$names"; then zip_fixture "$qa_tmp/fx/$name" "$out/fx-$name.zip"; fi
  done
}

# terminal_fixture <file>: gate T1's 5 MiB print (QaTerminalRun.Sentinel; keep in sync); prints the file.
terminal_fixture() {
  python3 -I - "$1.partial" <<'PY'
import sys

chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789" * 3
with open(sys.argv[1], "wb") as f:
    for i in range(65535):
        f.write(f"{i:05d} {chars[i % 62:i % 62 + 72]}\r\n".encode("ascii"))
    f.write(("QA-TERMINAL-5MB-SENTINEL-7F3A9C".ljust(78, ".") + "\r\n").encode("ascii"))
PY
  mv "$1.partial" "$1"
  echo "$1"
}

# terminal_escape_fixtures <out>: M10 task 3.5's escape fixtures (QaTerminalCaseRun's markers and link labels; keep in
# sync), printed by the shell's type / Get-Content so no shell has to emit ESC; prints each file.
terminal_escape_fixtures() {
  python3 -I - "$1" <<'PY'
import base64
import os
import sys

out = sys.argv[1]
esc, bel, st = "\x1b", "\x07", "\x1b\\"
payload = base64.b64encode(b"histq-osc52-payload").decode("ascii")


def link(uri, label):
    return f"{esc}]8;;{uri}{st}{label}{esc}]8;;{st}\r\n"


files = {
    "terminal-dsr.txt": "QA-TERMINAL-REPLAY-MARK-5B21\r\n" + esc + "[6n\r\n",
    "terminal-osc52.txt": f"{esc}]52;c;{payload}{bel}QA-TERMINAL-OSC52-DONE\r\n",
    "terminal-osc8.txt": link("file:///C:/Windows/win.ini", "histq-link-file")
    + link("javascript:alert(1)", "histq-link-js")
    + link("https://example.invalid/", "histq-link-web")
    + "QA-TERMINAL-OSC8-DONE\r\n",
}
for name, text in files.items():
    path = os.path.join(out, name)
    with open(path + ".partial", "wb") as f:
        f.write(text.encode("ascii"))
    os.replace(path + ".partial", path)
    print(path)
PY
}

perf_fixtures() {
  [ $# -le 1 ] || usage
  local out="${1:-$HOME/Downloads/HistqQA-data}"
  local big=0 extra=0 long_conflict=0 many_refs=0 names="" name
  if [ -e "$out/fx-big-1m.zip" ]; then
    echo "$out/fx-big-1m.zip exists: skipped"
  else
    big=1
    names="big-1m"
  fi
  for name in deep-file big-file big-conflict long-line many-files; do
    if [ -e "$out/fx-$name.zip" ]; then
      echo "$out/fx-$name.zip exists: skipped"
    else
      extra=1
      names="$names $name"
    fi
  done
  if [ -e "$out/fx-long-conflict.zip" ]; then
    echo "$out/fx-long-conflict.zip exists: skipped"
  else
    long_conflict=1
  fi
  if [ -e "$out/fx-many-refs.zip" ]; then
    echo "$out/fx-many-refs.zip exists: skipped"
  else
    many_refs=1
  fi
  [ -n "$names" ] || [ "$long_conflict" -eq 1 ] || [ "$many_refs" -eq 1 ] || return 0
  mkdir -p "$out"
  qa_tmp="$(mktemp -d "${TMPDIR:-/tmp}/histq-qa-perf.XXXXXX")"
  if [ -n "$names" ]; then
    set -- "$qa_tmp/fx" --portable
    if [ "$big" -eq 1 ]; then set -- "$@" --big 1000000; fi
    if [ "$extra" -eq 1 ]; then set -- "$@" --perf-extra; fi
    "$repo_root/scripts/make-fixtures.sh" "$@" >/dev/null
  fi
  if [ "$big" -eq 1 ]; then
    # As the Mac's big-cg (CONTRIBUTING.md): a commit-graph, git's own maintenance off.
    env GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 git -C "$qa_tmp/fx/big" -c maintenance.auto=false -c gc.auto=0 \
      commit-graph write --reachable
    mv "$qa_tmp/fx/big" "$qa_tmp/fx/big-1m"
  fi
  # make-fixtures.sh's local_config sets the identity, not core.autocrlf: the write checks need it off in the repo.
  for name in big-conflict long-line; do
    if has_word "$name" "$names"; then
      env GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 git -C "$qa_tmp/fx/$name" config core.autocrlf false
    fi
  done
  if [ "$long_conflict" -eq 1 ]; then
    long_conflict_fixture "$qa_tmp/fx/long-conflict"
    names="$names long-conflict"
  fi
  if [ "$many_refs" -eq 1 ]; then
    # The Mac's many-refs (CONTRIBUTING.md: --big 50000 --many-refs), in a scratch root of its own: it is an APFS clone
    # of that root's big, which the 1M build above must not be.
    "$repo_root/scripts/make-fixtures.sh" "$qa_tmp/mr" --big 50000 --many-refs --portable >/dev/null
    mkdir -p "$qa_tmp/fx"
    mv "$qa_tmp/mr/many-refs" "$qa_tmp/fx/many-refs"
    names="$names many-refs"
  fi
  for name in $names; do
    zip_fixture "$qa_tmp/fx/$name" "$out/fx-$name.zip"
    case "$name" in
      big-conflict | long-line | long-conflict | many-files | many-refs) check_perf_zip "$name" "$out/fx-$name.zip" ;;
    esac
  done
}

# long_conflict_fixture <dir>: the long-line conflict pane's repo (see "perf-fixtures"), hermetic and fixed like
# stash_fixture's (own HOME, no user or system config, a fixed identity and dates), with its identity and
# core.autocrlf=false in its own config. main (HEAD, side A) puts a 1,000,000-byte line (999,999 bytes and its newline)
# where feature (side B) puts a short one; merging feature into main stops on long.txt with that one region.
long_conflict_fixture() {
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
    printf '# Long conflict fixture\n\nMerging feature into main stops on long.txt.\n' >README.md
    printf 'first line\nbase line\nlast line\n' >long.txt
    git add README.md long.txt
    GIT_AUTHOR_DATE="1767272400 +0000" GIT_COMMITTER_DATE="1767272400 +0000" git commit -q -m "Add the long conflict fixture"
    git switch -q -c feature
    printf 'first line\nshort line from feature\nlast line\n' >long.txt
    GIT_AUTHOR_DATE="1767276000 +0000" GIT_COMMITTER_DATE="1767276000 +0000" git commit -q -am "Change the middle line"
    git switch -q main
    # The long line: ASCII, the same bytes on every run.
    python3 -I - long.txt <<'PY'
import sys
size = 1_000_000
line = 'let data = "'
pattern = "0123456789abcdefghijklmnopqrstuvwxyz"
body = (pattern * (size // len(pattern) + 1))[: size - 1 - len(line) - 2]
line = line + body + '";'
assert len(line) == size - 1, len(line)
with open(sys.argv[1], "wb") as f:
    f.write(b"first line\n" + line.encode("ascii") + b"\nlast line\n")
PY
    GIT_AUTHOR_DATE="1767279600 +0000" GIT_COMMITTER_DATE="1767279600 +0000" \
      git commit -q -am "Make the middle line 1,000,000 bytes"
    if git merge --no-edit feature >/dev/null 2>&1; then die "fx-long-conflict: the merge did not stop"; fi
    [ -f .git/MERGE_HEAD ] || die "fx-long-conflict: no MERGE_HEAD"
  )
  rm -rf "$dir.home"
}

# check_perf_zip <name> <zip>: big-conflict, long-line or long-conflict checked on an unzipped copy (index and object
# reads only, which an unzipped copy's stale stat data doesn't change); prints "OK <name>: ..." or deletes the zip
# (so the next run builds it again) and fails.
check_perf_zip() {
  local name="$1" zip="$2" copy="$qa_tmp/check/$1" facts
  rm -rf "$copy"
  mkdir -p "$qa_tmp/check"
  ditto -x -k "$zip" "$qa_tmp/check"
  [ -d "$copy/.git" ] || { rm -f "$zip"; die "fx-$name: the zip has no $name/.git"; }
  if ! facts="$(perf_zip_facts "$name" "$copy")"; then
    rm -f "$zip"
    die "fx-$name: check failed on the unzipped copy (zip deleted)"
  fi
  echo "OK $name: $facts"
}

# perf_zip_facts <name> <dir>: prints the checked facts on one line; prints the failure on stderr and exits non-zero.
perf_zip_facts() (
  local name="$1" dir="$2"
  local git=(env GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 git -C "$dir")
  fail() { echo "qa-data: fx-$name: $*" >&2; exit 1; }
  case "$name" in
    big-conflict | long-line | long-conflict)
      [ -n "$("${git[@]}" config --local user.name)" ] || fail "no user.name in the repo's config"
      [ -n "$("${git[@]}" config --local user.email)" ] || fail "no user.email in the repo's config"
      [ "$("${git[@]}" config --local core.autocrlf)" = false ] || fail "core.autocrlf is not false in the repo's config"
      ;;
  esac
  local path stages paths size regions
  case "$name" in
    many-files)
      local files
      files="$("${git[@]}" ls-files | wc -l | tr -d ' ')"
      [ "$files" = 50001 ] || fail "$files tracked files, not 50,001 (README.md and 50,000 under pkgNN/modNN/)"
      [ -f "$dir/pkg49/mod49/file19.txt" ] || fail "pkg49/mod49/file19.txt is not in the working tree"
      echo "$files tracked files (README.md and 50,000 under pkgNN/modNN/), HEAD $("${git[@]}" rev-parse --short HEAD)"
      ;;
    many-refs)
      local heads upstreams remotes tags
      heads="$("${git[@]}" for-each-ref --format='%(refname)' refs/heads | wc -l | tr -d ' ')"
      upstreams="$("${git[@]}" for-each-ref --format='%(upstream)' refs/heads | grep -c . || true)"
      remotes="$("${git[@]}" for-each-ref --format='%(refname)' refs/remotes | wc -l | tr -d ' ')"
      tags="$("${git[@]}" for-each-ref --format='%(refname)' refs/tags | wc -l | tr -d ' ')"
      [ "$heads" = 502 ] || fail "$heads local branches, not 502 (main, topic and 500 feature/bNNNN)"
      [ "$upstreams" = 200 ] || fail "$upstreams local branches with an upstream, not 200"
      [ "$remotes" = 5001 ] || fail "$remotes remote refs, not 5,001 (origin/HEAD, origin/main, 4,999 others)"
      [ "$tags" = 2000 ] || fail "$tags tags, not 2,000"
      echo "$heads local branches ($upstreams with an upstream), $remotes remote refs, $tags tags," \
        "$("${git[@]}" rev-list --count HEAD) commits on HEAD"
      ;;
    big-conflict | long-conflict)
      path=Sources/Conflict.swift
      [ "$name" = big-conflict ] || path=long.txt
      [ -f "$dir/.git/MERGE_HEAD" ] || fail "no MERGE_HEAD"
      paths="$("${git[@]}" ls-files -u | cut -f2 | sort -u | tr '\n' ' ')"
      [ "$paths" = "$path " ] || fail "unmerged paths are '$paths', not '$path'"
      stages="$("${git[@]}" ls-files -u -- "$path" | awk '{print $3}' | sort | tr -d '\n')"
      [ "$stages" = 123 ] || fail "$path has stages '$stages', not 1, 2 and 3"
      size="$(wc -c <"$dir/$path" | tr -d ' ')"
      [ "$size" -lt 2000000 ] || fail "$path is $size bytes, not under 2,000,000"
      regions="$(grep -c '^<<<<<<<' "$dir/$path" || true)"
      if [ "$name" = big-conflict ]; then
        [ "$regions" = 200 ] || fail "$path has $regions conflict regions, not 200"
        echo "MERGE_HEAD, 1 unmerged path $path (stages 1 2 3), $regions conflict regions, $size bytes"
      else
        [ "$regions" = 1 ] || fail "$path has $regions conflict regions, not 1"
        local sides
        sides="$(python3 -I - "$dir/$path" <<'PY'
import sys
lines = open(sys.argv[1], "rb").read().split(b"\n")
start = next(i for i, l in enumerate(lines) if l.startswith(b"<<<<<<<"))
mid = next(i for i, l in enumerate(lines) if l.startswith(b"======="))
end = next(i for i, l in enumerate(lines) if l.startswith(b">>>>>>>"))
a, b = lines[start + 1 : mid], lines[mid + 1 : end]
print(len(a), len(a[0]) if len(a) == 1 else -1, len(b), len(b[0]) if len(b) == 1 else -1)
PY
)"
        local a_lines a_len b_lines b_len
        read -r a_lines a_len b_lines b_len <<<"$sides"
        [ "$a_lines" = 1 ] && [ "$a_len" = 999999 ] || fail "side A is $a_lines line(s) of $a_len bytes, not 1 of 999,999"
        [ "$b_lines" = 1 ] && [ "$b_len" -lt 100 ] || fail "side B is $b_lines line(s) of $b_len bytes, not 1 short one"
        [ "$("${git[@]}" cat-file -s :2:"$path")" -gt 1000000 ] || fail "stage 2 (ours) is not the long side"
        echo "MERGE_HEAD, 1 unmerged path $path (stages 1 2 3), 1 conflict region (side A 1 line of $a_len bytes" \
          "+ newline, side B 1 line of $b_len bytes), $size bytes"
      fi
      ;;
    long-line)
      path=data/long.json
      size="$("${git[@]}" cat-file -s "HEAD:$path")"
      [ "$size" = 1000000 ] || fail "HEAD's $path is $size bytes, not 1,000,000"
      [ "$("${git[@]}" cat-file -s "HEAD~1:$path")" = 1000000 ] || fail "HEAD~1's $path is not 1,000,000 bytes"
      local lines
      lines="$("${git[@]}" cat-file -p "HEAD:$path" | wc -l | tr -d ' ')"
      [ "$lines" = 1 ] || fail "HEAD's $path has $lines lines, not 1"
      local numstat
      numstat="$("${git[@]}" diff-tree --no-commit-id --numstat HEAD -- "$path" | cut -f1,2 | tr '\t' ' ')"
      [ "$numstat" = "1 1" ] || fail "HEAD changes '$numstat' lines of $path, not 1 1"
      echo "tracked $path, 1 line of $((size - 1)) bytes + newline, HEAD changes it (numstat $numstat), $size bytes"
      ;;
    *) fail "unknown perf fixture" ;;
  esac
)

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

check_conflict() {
  [ $# -eq 2 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  is_count "$2" || die "<limitMs> must be a positive number"
  python3 -I - "$1" "$2" <<'PY'
import json
import statistics
import sys

path, limit = sys.argv[1], int(sys.argv[2])
with open(path, encoding="utf-8-sig") as f:
    probe = json.load(f)
failed = False


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


def number(value):
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) else None


if not isinstance(probe, dict):
    print("FAIL  conflict-run.json is not a JSON object")
    sys.exit(1)
print(f"INFO  spec: {probe.get('spec')}  regions: {probe.get('regions')}")
if "variants" in probe:
    print(f"INFO  variants: {json.dumps(probe.get('variants'))}")
if "output" in probe:
    print(f"INFO  output: {json.dumps(probe.get('output'))}")
steps = probe.get("steps") if isinstance(probe.get("steps"), list) else []


def parts(value):
    return " ".join(f"{k}={v}" for k, v in value.items()) if isinstance(value, dict) else json.dumps(value)


for step in steps:
    tick = f" tickMs={step.get('tickMs')} patch={step.get('patch')} lines={step.get('lines')}" if "tickMs" in step else ""
    if "editMs" in step:
        tick += f" editMs={step.get('editMs')} region={step.get('region')} patch={step.get('patch')} lines={step.get('lines')}"
    if "typedMs" in step:
        tick += f" typedMs={step.get('typedMs')} patch={step.get('patch')}"
    if "settleMs" in step and "splitMs" not in step:
        tick += f" settleMs={step.get('settleMs')}"
    error = f" error: {step.get('error')}" if step.get("error") else ""
    print(f"INFO  {step.get('step')}: ok={json.dumps(step.get('ok'))}{tick} mismatch={step.get('mismatch')}{error}")
    if "splitMs" in step or "handlers" in step:
        print(f"INFO    splitMs: {parts(step.get('splitMs'))} | handlers: {parts(step.get('handlers'))} | "
              f"replaces={step.get('replaces')} readOnlyToggled={json.dumps(step.get('readOnlyToggled'))} "
              f"settleMs={step.get('settleMs')}")
    extra = [f"{key}={step.get(key)}" for key in ("paragraphDelta", "poolSize", "poolRefills", "softBreaks",
                                                         "scrollableHeight") if key in step]
    if extra:
        print(f"INFO    {' '.join(extra)}")
for field, name in (("editMs", "edit"), ("typedMs", "typed")):
    found = [number(step.get(field)) for step in steps if field in step]
    if found:
        known = [t for t in found if t is not None]
        print(f"INFO  {name} steps: {len(found)}, median {field}: {statistics.median(known) if known else None}  "
              f"max {field}: {max(known) if known else None} (never ticks: not graded)")
if "idleSettleMs" in probe:
    print(f"INFO  idleSettleMs: {probe.get('idleSettleMs')} (two frames with no edit before the first step)")
check(probe.get("ok") is True, f"ok: {json.dumps(probe.get('ok'))}" + (f"  error: {probe.get('error')}" if probe.get("error") else ""))
check(bool(steps) and all(step.get("ok") is True for step in steps),
      f"every step ok: {sum(step.get('ok') is True for step in steps)} of {len(steps)}")
ticks = [number(step.get("tickMs")) for step in steps if "tickMs" in step]
timed = [t for t in ticks if t is not None]
check(len(timed) >= 10 and len(timed) == len(ticks), f"at least 10 ticks timed: {len(timed)} of {len(ticks)}")
median = statistics.median(timed) if timed else None
check(median is not None and len(timed) >= 10 and median <= limit, f"median tickMs <= {limit} over at least 10 ticks: {median}")
# The probe's count, and each check it counted: a missing one is a FAIL, never 0.
mismatches = [probe.get("loadMismatch")] + [step.get("mismatch") for step in steps]
check(number(probe.get("mismatch")) == 0 and bool(steps) and all(number(m) == 0 for m in mismatches),
      f"mismatch 0 (Output's text = the merge's Output after the load and every step): mismatch "
      f"{json.dumps(probe.get('mismatch'))}, loadMismatch {json.dumps(probe.get('loadMismatch'))}, steps "
      f"{[step.get('mismatch') for step in steps]}")
check(number(probe.get("placeholderFrame")) == 1,
      f"placeholderFrame 1: {json.dumps(probe.get('placeholderFrame'))} "
      f"(placeholderAtSelect {json.dumps(probe.get('placeholderAtSelect'))})")
# Probes that write "output" (Output's rows, fallback C) or "variants" (the RichEditBox probes, [] without
# -HistqOutputVariant) also write outputScroll: graded there, a missing one a FAIL; an older run's file has neither
# and is not graded on it.
scroll = probe.get("outputScroll") if isinstance(probe.get("outputScroll"), dict) else {}
scroll_text = (f"found={json.dumps(scroll.get('found'))} settled={json.dumps(scroll.get('settled'))} "
               f"offsetAfterLoad={scroll.get('offsetAfterLoad')} topLine={scroll.get('topLine')} "
               f"expectedTopLine={scroll.get('expectedTopLine')} jumpTopLine={scroll.get('jumpTopLine')} paneATopLine={scroll.get('paneATopLine')} "
               f"pitch={scroll.get('pitch')} scrollableHeight={scroll.get('scrollableHeight')} "
               f"aligned={json.dumps(scroll.get('aligned'))}")
if "output" in probe or "variants" in probe:
    check(scroll.get("found") is True and scroll.get("aligned") is True,
          f"Output scroll linked and aligned after the load: {scroll_text}")
else:
    print(f"INFO  Output scroll linked and aligned after the load: not graded (a run without outputScroll)")
print(f"INFO  median tickMs: {median}  maxTickMs: {probe.get('maxTickMs')}  loadMs: {probe.get('loadMs')} (load and max: "
      "measurement only)")
rows = probe.get("longRowMs") if isinstance(probe.get("longRowMs"), dict) else {}
note = f" ({probe.get('longRowNote')})" if "longRowNote" in probe else ""
print(f"INFO  longRowMs: a={rows.get('a')} b={rows.get('b')} output={rows.get('output')}{note}")
sys.exit(1 if failed else 0)
PY
}

check_conflict_writes() {
  [ $# -ge 1 ] || usage
  local file="$1" chooser=""
  shift
  while [ $# -gt 0 ]; do
    case "$1" in
      --chooser) [ $# -ge 2 ] || usage; chooser="$2"; shift 2 ;;
      *) usage ;;
    esac
  done
  [ -f "$file" ] || die "no such file: $file"
  python3 -I - "$file" "$chooser" <<'PY'
import json
import sys

path, chooser = sys.argv[1], sys.argv[2]
with open(path, encoding="utf-8-sig") as f:
    probe = json.load(f)
failed = False


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


if not isinstance(probe, dict):
    print("FAIL  conflict-run.json is not a JSON object")
    sys.exit(1)
print(f"INFO  spec: {probe.get('spec')}  chooser: {probe.get('chooser')}  regions: {probe.get('regions')}")
steps = probe.get("steps") if isinstance(probe.get("steps"), list) else []
writes = [step for step in steps if isinstance(step, dict) and step.get("write") is True]
check(probe.get("ok") is True, f"ok: {json.dumps(probe.get('ok'))}" + (f"  error: {probe.get('error')}" if probe.get("error") else ""))
check(bool(steps) and all(isinstance(step, dict) and step.get("ok") is True for step in steps),
      f"every step ok: {sum(isinstance(step, dict) and step.get('ok') is True for step in steps)} of {len(steps)}")
check(bool(writes), f"at least one write step: {len(writes)}")
check(probe.get("placeholderFrame") == 1, f"placeholderFrame 1: {json.dumps(probe.get('placeholderFrame'))}")
check(probe.get("wipSelected") == probe.get("path"),
      f"the WIP panel shows the open conflicted path selected: wipSelected {json.dumps(probe.get('wipSelected'))}, "
      f"path {json.dumps(probe.get('path'))}")
if chooser:
    check((probe.get("chooser") or "text") == chooser, f"chooser {chooser}: {json.dumps(probe.get('chooser'))}")


def blob(value):
    return value if isinstance(value, str) and len(value) >= 40 else None


for step in steps:
    if not isinstance(step, dict):
        continue
    name = str(step.get("step"))
    fields = " ".join(f"{key}={json.dumps(step.get(key))}" for key in (
        "done", "dirty", "prompted", "answer", "tool", "unmerged", "indexBlob", "expectedBlob", "indexMatches",
        "worktreeMatches", "fileExists", "editorStillOpen", "shownFile", "shows") if key in step)
    error = f" error: {step.get('error')}" if step.get("error") else ""
    print(f"INFO  {name}: ok={json.dumps(step.get('ok'))} {fields}{error}")
    if step.get("write") is not True:
        continue
    kind = name.split(":", 1)[0]
    done = step.get("done") is True
    staged = blob(step.get("indexBlob"))
    wanted = blob(step.get("expectedBlob"))
    if kind in ("save", "take", "keep", "mergetool"):
        check(done and step.get("unmerged") is False and staged is not None and staged == wanted,
              f"{name}: resolved with the expected blob staged ({staged} = {wanted})")
    elif kind == "chunks":
        before, after = step.get("stagesBefore"), step.get("stagesAfter")
        check(done and step.get("unmerged") is True and step.get("worktreeMatches") is True
              and isinstance(before, list) and bool(before) and before == after,
              f"{name}: still unmerged on the same stages, the labelled-marker output on disk")
    elif kind == "delete":
        check(done and step.get("unmerged") is False and "indexBlob" not in step and step.get("fileExists") is False,
              f"{name}: no index entry and no file left")
    elif kind == "leave":
        dirty = step.get("dirty") is True
        answer = step.get("answer") or "cancel"
        still_open = dirty and answer == "cancel"
        ok = done and step.get("prompted") is dirty and step.get("editorStillOpen") is still_open
        if dirty and answer == "save":
            ok = ok and step.get("unmerged") is False and staged is not None and staged == wanted
        else:
            ok = ok and step.get("unmerged") is True
        check(ok, f"{name}: prompted exactly when dirty ({dirty}), editor open {still_open}, written only by Save")
    else:
        check(False, f"{name}: unknown write step")
sys.exit(1 if failed else 0)
PY
}

check_rebase() {
  [ $# -eq 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$1" <<'PY'
import json
import sys

path = sys.argv[1]
with open(path, encoding="utf-8-sig") as f:
    probe = json.load(f)
failed = False


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


if not isinstance(probe, dict):
    print("FAIL  rebase-run.json is not a JSON object")
    sys.exit(1)
print(f"INFO  spec: {probe.get('spec')}  base: {probe.get('base')}  upstream: {probe.get('upstream')}")
print(f"INFO  sheetSkeletonMs: {probe.get('sheetSkeletonMs')}  listMs: {probe.get('listMs')}  "
      f"startToRefreshMs: {probe.get('startToRefreshMs')}  bannerShown: {probe.get('bannerShown')}")
check(probe.get("ok") is True and not probe.get("error"),
      f"ok: {json.dumps(probe.get('ok'))}" + (f"  error: {probe.get('error')}" if probe.get("error") else ""))

# The spec, as the probe parses it: <base>:[order=<i,j,...>;]<action>,<action>,...
spec = probe.get("spec") if isinstance(probe.get("spec"), str) else ""
order, actions = None, None
if ":" in spec:
    parts = spec.split(":", 1)[1].split(";")
    try:
        if len(parts) == 2 and parts[0].startswith("order="):
            order = [int(text) for text in parts[0][len("order="):].split(",")]
            parts = parts[1:]
        if len(parts) == 1 and parts[0]:
            actions = parts[0].split(",")
    except ValueError:
        actions = None
check(actions is not None, f"the spec parses: {json.dumps(spec)}")
actions = actions or []

rows = probe.get("rows") if isinstance(probe.get("rows"), list) else []
arranged = probe.get("arranged") if isinstance(probe.get("arranged"), list) else []
commits = [row.get("commit") for row in rows if isinstance(row, dict)]
placed = [row.get("commit") for row in arranged if isinstance(row, dict)]
check(bool(commits) and sorted(commits) == sorted(placed), f"the rows started are the rows read: {len(placed)} of {len(commits)}")
wanted_order = commits if order is None else [commits[i] for i in order if 0 <= i < len(commits)]
check(placed == wanted_order and (order is None or sorted(order) == list(range(len(commits)))),
      "the rows are in the spec's order")
kinds = {"pick": "Pick", "squash": "Squash", "fixup": "Fixup", "drop": "Drop", "edit": "Edit"}
expected_actions = [("Reword" if word.startswith("reword=") else kinds.get(word, "?")) for word in actions]
started_actions = [row.get("action") for row in arranged if isinstance(row, dict)]
check(started_actions == expected_actions, f"the rows' actions are the spec's: {started_actions}")

expected = []
for word, row in zip(actions, arranged):
    if not isinstance(row, dict):
        continue
    if word in ("pick", "edit"):
        expected.append(row.get("subject"))
    elif word.startswith("reword="):
        expected.append(word[len("reword="):].replace("_", " ").split("\n")[0].strip())
subjects = probe.get("subjects")
print(f"INFO  subjects: {json.dumps(subjects)}")
check(subjects == expected, f"the subjects after are the spec's: expected {json.dumps(expected)}")
check(probe.get("expectedSubjects") == expected, "the probe's expectedSubjects agree")
check(probe.get("done") is True and probe.get("outcome") == "Done",
      f"the rebase went through: done {json.dumps(probe.get('done'))}, outcome {json.dumps(probe.get('outcome'))}")
check(probe.get("operation") is None, f"no operation in progress after it: {json.dumps(probe.get('operation'))}")
check(probe.get("journalTitle") == "Interactive rebase", f"Undo names it: {json.dumps(probe.get('journalTitle'))}")
check(probe.get("undoDone") is True and probe.get("undoRestored") is True,
      f"Undo restores the state before it: done {json.dumps(probe.get('undoDone'))}, "
      f"restored {json.dumps(probe.get('undoRestored'))}")
check(probe.get("redoDone") is True and probe.get("redoRestored") is True,
      f"Redo restores the state after it: done {json.dumps(probe.get('redoDone'))}, "
      f"restored {json.dumps(probe.get('redoRestored'))}")
check(probe.get("rebaseFolderLeft") is False, f"the rebase folder is removed: left {json.dumps(probe.get('rebaseFolderLeft'))}")
frame = probe.get("skeletonFrame")
check(probe.get("skeletonAtOpen") is True and isinstance(frame, int) and not isinstance(frame, bool) and 1 <= frame <= 2,
      f"the sheet's skeleton at the click: skeletonAtOpen {json.dumps(probe.get('skeletonAtOpen'))}, "
      f"skeletonFrame {json.dumps(frame)}")
toasts = probe.get("toasts") if isinstance(probe.get("toasts"), list) else None
check(toasts == [], f"no failure or warning toast: {json.dumps(toasts)}")
sys.exit(1 if failed else 0)
PY
}

check_activity() {
  [ $# -ge 1 ] || usage
  local file=$1
  shift
  local secrets=() titles=()
  while [ $# -gt 0 ]; do
    case $1 in
      --secret)
        [ $# -ge 2 ] && [ -n "$2" ] || usage
        secrets+=("$2")
        shift 2
        ;;
      *)
        titles+=("$1")
        shift
        ;;
    esac
  done
  [ ${#titles[@]} -ge 1 ] || usage
  [ -f "$file" ] || die "no such file: $file"
  QA_LEAK_PATTERNS="$leak_patterns" python3 -I - "$file" ${#secrets[@]} ${secrets[@]+"${secrets[@]}"} "${titles[@]}" <<'PY'
import json
import os
import re
import sys

path = sys.argv[1]
count = int(sys.argv[2])
secrets = sys.argv[3:3 + count]
titles = sys.argv[3 + count:]
with open(path, encoding="utf-8-sig") as f:
    probe = json.load(f)
failed = False


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


if not isinstance(probe, dict):
    print("FAIL  activity-log.json is not a JSON object")
    sys.exit(1)
entries = probe.get("entries") if isinstance(probe.get("entries"), list) else []
entries = [entry for entry in entries if isinstance(entry, dict)]
print(f"INFO  rowsAtOpen: {probe.get('rowsAtOpen')}  sessionEntries: {probe.get('sessionEntries')}  "
      f"entries: {len(entries)}")
for entry in entries:
    print(f"INFO  {entry.get('outcome')}: {json.dumps(entry.get('title'))}")
check(probe.get("ok") is True and not probe.get("error"),
      f"ok: {json.dumps(probe.get('ok'))}" + (f"  error: {probe.get('error')}" if probe.get("error") else ""))
check(probe.get("modalShown") is True, f"the Activity log opened: modalShown {json.dumps(probe.get('modalShown'))}")
shown = [entry.get("title") for entry in entries]
check(shown == titles, f"the outcomes, newest first, are the run's: expected {json.dumps(titles)}")
failures = [entry for entry in entries if entry.get("outcome") == "failure"]
check(all(entry.get("detail") or entry.get("message") for entry in failures),
      f"every failure has its detail or message: {len(failures)} failure(s)")
userinfo = re.compile(r"[A-Za-z][A-Za-z0-9+.-]*://[^\s/@]+@")
tokens = [(name, re.compile(rx)) for name, rx in
          (line.split(" ", 1) for line in os.environ["QA_LEAK_PATTERNS"].splitlines() if line)]
leaks = []
for entry in entries:
    for field in ("title", "detail", "message"):
        text = entry.get(field)
        if not isinstance(text, str):
            continue
        if userinfo.search(text):
            leaks.append(f"{field} holds a URL's userinfo")
        names = [name for name, rx in tokens if rx.search(text)]
        if names:
            leaks.append(f"{field} holds a token's text ({', '.join(names)})")
        if any(secret in text for secret in secrets):
            leaks.append(f"{field} holds a --secret")
check(not leaks, "no credential or token text in the log" + (": " + "; ".join(sorted(set(leaks))) if leaks else ""))
sys.exit(1 if failed else 0)
PY
}

check_longline() {
  [ $# -eq 3 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  [ -f "$2" ] || die "no such file: $2"
  is_count "$3" || die "<limitMs> must be a positive number"
  python3 -I - "$1" "$2" "$3" <<'PY'
import json
import sys

line_path, conflict_path, limit = sys.argv[1], sys.argv[2], int(sys.argv[3])
# The fixtures' 1 MB line: 999,999 bytes (ASCII) before its newline.
LONG = 999_999
failed = False


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


def number(value):
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) else None


def load(path, name):
    with open(path, encoding="utf-8-sig") as f:
        probe = json.load(f)
    if not isinstance(probe, dict):
        check(False, f"{name} is not a JSON object")
        return {}
    check(probe.get("ok") is True, f"{name} ok: {json.dumps(probe.get('ok'))}" + (
        f"  error: {probe.get('error')}" if probe.get("error") else ""))
    return probe


def row(name, ms, length, cut):
    """One 1 MB row's draw: timed within the limit, and the row is the long line, drawn cut with the mark."""
    value = number(ms)
    check(value is not None and value >= 0 and value <= limit, f"{name} draw <= {limit} ms: {json.dumps(ms)}")
    check(number(length) is not None and length >= LONG and cut is True,
          f"{name} is the 1 MB line, drawn cut: length {json.dumps(length)}, cut {json.dumps(cut)}")


line = load(line_path, "long-line.json")
print(f"INFO  long-line: spec {line.get('spec')}, diff mode {line.get('diffMode')}, wraps {json.dumps(line.get('diffWraps'))}")
row("the diff table's row", line.get("diffRowMs"), line.get("diffRowLength"), line.get("diffRowCut"))
row("the blame's row", line.get("blameRowMs"), line.get("blameRowLength"), line.get("blameRowCut"))
conflict = load(conflict_path, "conflict-run.json")
print(f"INFO  conflict-run: spec {conflict.get('spec')}, regions {conflict.get('regions')}, loadMs {conflict.get('loadMs')}")


def side(field, key):
    value = conflict.get(field)
    return value.get(key) if isinstance(value, dict) else None


row("conflict pane A's row", side("longRowMs", "a"), side("longRowLength", "a"), side("longRowCut", "a"))
note = f" ({conflict.get('longRowNote')})" if "longRowNote" in conflict else ""
print(f"INFO  conflict pane B: {side('longRowMs', 'b')} ms (length {side('longRowLength', 'b')}); Output: "
      f"{json.dumps(side('longRowMs', 'output'))} ms (length {json.dumps(side('longRowLength', 'output'))}){note}")
sys.exit(1 if failed else 0)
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

# diff_nonascii_fixture <dir>: gate D1's repo (see "fixtures"; M11 task 8.4), made as diff_fixture: its own HOME, no
# user or system config, a fixed identity and fixed dates, so it is the same on every run.
diff_nonascii_fixture() {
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
    # nonascii_files <version>: src/Wide.txt and src/Other.txt; version 2 rewrites every fifth line of both.
    nonascii_files() {
      python3 -I - "$1" src/Wide.txt src/Other.txt <<'PY_FILES'
import sys

version = int(sys.argv[1])
# Fixed tables (no locale, no randomness): the same bytes on every run.
cjk = "春夏秋冬日月火水木金土山川田人口目耳手足雨風雪花鳥魚犬猫空海天地東西南北上下左右中大小高低長短新古白黒赤青朝昼夜星森林竹石光音"
accents = "àéîõüçñåøßÿÉÈÊËệơưăđ"
emoji = ["\U0001F642", "\U0001F680", "\U0001F30D", "\U0001F389", "✅"]
wide = []
for i in range(1, 10001):
    count = (10, 30, 50, 70)[i % 4]
    start = (i * 7) % len(cjk)
    han = "".join(cjk[(start + k) % len(cjk)] for k in range(count))
    latin = "".join(accents[(i + k) % len(accents)] for k in range(10))
    mark = emoji[i % len(emoji)]
    if version == 2 and i % 5 == 0:
        wide.append(f"{i:05d} 改 {latin} {han} {mark}{mark}")
    else:
        wide.append(f"{i:05d} {han} {latin} {mark}")
other = []
for i in range(1, 3001):
    if version == 2 and i % 5 == 0:
        other.append(f"line {i:04d}: changed in the second version, value {i * 3}")
    else:
        other.append(f"line {i:04d}: the first version, value {i}")
with open(sys.argv[2], "w", encoding="utf-8", newline="\n") as f:
    f.write("\n".join(wide) + "\n")
with open(sys.argv[3], "w", encoding="ascii", newline="\n") as f:
    f.write("\n".join(other) + "\n")
PY_FILES
    }
    printf '# Non-ASCII diff fixture\n\nsrc/Wide.txt has 10,000 lines of wrapped non-ASCII text.\n' >README.md
    nonascii_files 1
    git add README.md src/Wide.txt src/Other.txt
    GIT_AUTHOR_DATE="1767229200 +0000" GIT_COMMITTER_DATE="1767229200 +0000" git commit -q -m "Add the wide file"
    nonascii_files 2
    git add src/Wide.txt src/Other.txt
    GIT_AUTHOR_DATE="1767232800 +0000" GIT_COMMITTER_DATE="1767232800 +0000" \
      git commit -q -m "Rewrite every fifth line"
    [ "$(git diff-tree --no-commit-id --numstat HEAD -- src/Wide.txt | cut -f1,2)" = "$(printf '2000\t2000')" ] \
      || die "fx-diff-nonascii: HEAD does not rewrite 2,000 lines of src/Wide.txt"
    [ "$(git diff-tree --no-commit-id --numstat HEAD -- src/Other.txt | cut -f1,2)" = "$(printf '600\t600')" ] \
      || die "fx-diff-nonascii: HEAD does not rewrite 600 lines of src/Other.txt"
    [ "$(git show HEAD:src/Wide.txt | wc -l | tr -d ' ')" = 10000 ] || die "fx-diff-nonascii: src/Wide.txt is not 10,000 lines"
    local size
    for size in "$(git cat-file -s HEAD:src/Wide.txt)" "$(git cat-file -s HEAD~1:src/Wide.txt)"; do
      [ "$size" -lt 2097152 ] || die "fx-diff-nonascii: src/Wide.txt is over the 2 MiB diff limit ($size bytes)"
    done
    [ "$(git show HEAD:src/Wide.txt | LC_ALL=C grep -c -v '[^ -~]' || true)" = 0 ] \
      || die "fx-diff-nonascii: a line of src/Wide.txt is ASCII only"
  )
  rm -rf "$dir.home"
}

# avatars_fixture <graph> <dir>: the avatar probe's repo (see "fixtures"; M9 task 13.5): a copy of the graph fixture
# <graph> with four empty commits on main, made with commit-tree and update-ref so the copy's index and working tree
# stay the graph's (a commit --allow-empty would take its staged changes), with fixed identities and dates.
avatars_fixture() {
  local graph="$1" dir="$2"
  cp -Rp "$graph" "$dir"
  mkdir -p "$dir.home"
  (
    cd "$dir"
    unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
      GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME
    export HOME="$dir.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
    export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=gc.auto GIT_CONFIG_VALUE_0=0
    [ "$(git symbolic-ref HEAD)" = refs/heads/main ] || die "fx-avatars: the graph fixture's HEAD is not main"
    local status tree n=0 when name email subject message head
    status="$(git status --porcelain=v1 --untracked-files=all)"
    tree="$(git rev-parse 'HEAD^{tree}')"
    # Each line: author name|author email|subject|body (\n escapes). After the graph's newest date (2026-01-01 21:00 UTC).
    while IFS='|' read -r name email subject message; do
      n=$((n + 1))
      when="$((1767301200 + n * 3600)) +0000"
      head="$(printf '%s%b' "$subject" "$message" | GIT_AUTHOR_NAME="$name" GIT_AUTHOR_EMAIL="$email" \
        GIT_COMMITTER_NAME="$name" GIT_COMMITTER_EMAIL="$email" GIT_AUTHOR_DATE="$when" GIT_COMMITTER_DATE="$when" \
        git commit-tree "$tree" -p HEAD -F -)"
      git update-ref -m "fx-avatars: $subject" refs/heads/main "$head"
    done <<'COMMITS'
Other|other@histq.invalid|Other-author|
Copilot|198982749+Copilot@users.noreply.github.com|Authored by Copilot|
Histq Fixture|fixture@histq.invalid|Four co-authors|\n\nCo-authored-by: Claude <noreply@anthropic.com>\nCo-authored-by: Ann <ann@histq.invalid>\nCo-authored-by: Bob <bob@histq.invalid>\nCo-authored-by: Cy <cy@histq.invalid>\n
Histq Fixture|fixture@histq.invalid|Co-authored by Claude|\n\nCo-authored-by: Claude <noreply@anthropic.com>\n
COMMITS
    [ "$(git log -4 --format='%s|%ae|%(trailers:key=Co-authored-by,valueonly,separator=%x2C)')" = \
      "Co-authored by Claude|fixture@histq.invalid|Claude <noreply@anthropic.com>
Four co-authors|fixture@histq.invalid|Claude <noreply@anthropic.com>,Ann <ann@histq.invalid>,Bob <bob@histq.invalid>,Cy <cy@histq.invalid>
Authored by Copilot|198982749+Copilot@users.noreply.github.com|
Other-author|other@histq.invalid|" ] || die "fx-avatars: the four commits are not as expected"
    [ "$(git status --porcelain=v1 --untracked-files=all)" = "$status" ] \
      || die "fx-avatars: the index or working tree changed"
    [ "$(git rev-list --count HEAD~4..HEAD)" = 4 ] && [ "$(git rev-parse 'HEAD^{tree}')" = "$tree" ] \
      || die "fx-avatars: HEAD is not four empty commits on the graph's main"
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

# conflicts_fixture <dir>: the conflict editor's write checks' repo (see "fixtures"), hermetic and fixed like
# stash_fixture's (own HOME, no user or system config, a fixed identity and dates), with its identity,
# core.autocrlf=false and the qa merge tool in its own config. main merging feature stops on six paths; checked in a
# copy, deleted after.
conflicts_fixture() {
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
    local t=1767290400
    commit() {
      t=$((t + 3600))
      GIT_AUTHOR_DATE="$t +0000" GIT_COMMITTER_DATE="$t +0000" git commit -q "$@"
    }
    # big.txt: 2,200,000 bytes of numbered text lines, its middle line <word> (over the 2 MiB + 1 KiB the editor
    # takes, on every stage).
    big() {
      python3 -I - "$1" <<'PY'
import sys
word = sys.argv[1]
lines = [f"line {n:07d} of the large conflict fixture, padded to a fixed width......\n" for n in range(30_000)]
lines[15_000] = f"middle line from {word}\n"
data = "".join(lines).encode("ascii")
assert len(data) > 2 * 1024 * 1024 + 1024, len(data)
with open("big.txt", "wb") as f:
    f.write(data)
PY
    }
    git init -q
    git symbolic-ref HEAD refs/heads/main
    git config user.name "Histq QA"
    git config user.email "qa@histq.invalid"
    git config core.autocrlf false
    # The qa merge tool: side B (theirs) as the result, no network, nothing to install.
    git config mergetool.qa.cmd 'cp "$REMOTE" "$MERGED"'
    git config mergetool.qa.trustExitCode true
    git config mergetool.keepBackup false
    printf '# Conflicts fixture\n\nMerging feature into main stops on six files.\n' >README.md
    printf 'one\ntwo\nthree\nfour\nfive\nsix\nseven\n' >lf.txt
    printf 'alpha\r\nbeta\r\ngamma\r\ndelta\r\n' >crlf.txt
    printf 'BIN\000base\000\001\002\003' >image.bin
    printf 'keep me\nor delete me\n' >deleted.txt
    printf 'caf\351 base\nna\357ve\n' >latin1.txt
    big base
    git add README.md lf.txt crlf.txt image.bin deleted.txt latin1.txt big.txt
    commit -m "Add the conflicts fixture"
    git switch -q -c feature
    printf 'one\ntwo from feature\nthree\nfour\nfive\nsix from feature\nseven\n' >lf.txt
    printf 'alpha\r\nbeta from feature\r\ngamma\r\ndelta\r\n' >crlf.txt
    printf 'BIN\000feature\000\004\005\006' >image.bin
    git rm -q deleted.txt
    printf 'caf\351 feature\nna\357ve\n' >latin1.txt
    big feature
    git add -A
    commit -m "Change every file on feature"
    git switch -q main
    printf 'one\ntwo from main\nthree\nfour\nfive\nsix from main\nseven\n' >lf.txt
    printf 'alpha\r\nbeta from main\r\ngamma\r\ndelta\r\n' >crlf.txt
    printf 'BIN\000main\000\007\010\011' >image.bin
    printf 'keep me\nor delete me, changed on main\n' >deleted.txt
    printf 'caf\351 main\nna\357ve\n' >latin1.txt
    big main
    git add -A
    commit -m "Change every file on main"
    if git merge --no-edit feature >/dev/null 2>&1; then die "fx-conflicts: the merge did not stop"; fi
    [ -f .git/MERGE_HEAD ] || die "fx-conflicts: no MERGE_HEAD"
    local stages
    stages="$(git ls-files -u -z | tr '\0' '\n' | awk -F'\t' '{ split($1, f, " "); print $2 " " f[3] }' | sort | tr '\n' ';')"
    [ "$stages" = "big.txt 1;big.txt 2;big.txt 3;crlf.txt 1;crlf.txt 2;crlf.txt 3;deleted.txt 1;deleted.txt 2;image.bin 1;image.bin 2;image.bin 3;latin1.txt 1;latin1.txt 2;latin1.txt 3;lf.txt 1;lf.txt 2;lf.txt 3;" ] \
      || die "fx-conflicts: unexpected unmerged stages: $stages"
    [ "$(git cat-file -s :2:big.txt)" -gt 2098176 ] || die "fx-conflicts: big.txt is not over 2 MiB + 1 KiB"
    grep -q $'\r' crlf.txt || die "fx-conflicts: crlf.txt lost its CRLF breaks"
    # The qa tool, in a copy: it stages stage 3 (theirs) of lf.txt.
    cp -R "$dir" "$dir.home/tool"
    cd "$dir.home/tool"
    local theirs
    theirs="$(git rev-parse :3:lf.txt)"
    git mergetool --no-prompt --tool=qa -- lf.txt >/dev/null 2>&1 || die "fx-conflicts: the qa merge tool failed"
    [ -z "$(git ls-files -u -- lf.txt)" ] || die "fx-conflicts: the qa merge tool left lf.txt unmerged"
    [ "$(git rev-parse :0:lf.txt)" = "$theirs" ] || die "fx-conflicts: the qa merge tool did not stage theirs"
    [ ! -e lf.txt.orig ] || die "fx-conflicts: the qa merge tool kept a backup"
  )
  rm -rf "$dir.home"
}

# submodules_fixture <dir>: the gitlink change card's repo (see "fixtures"; M11 task 10.4), built as M6's inline
# submodule setup (exit-m7's click-submodule prep: a local lib, sub added, moved 2 commits by a commit, then 1 more in
# the working tree), but hermetic and fixed like stash_fixture's (own HOME, no user or system config, a fixed identity
# and dates), so its commits are the same on every run. lib's origin is a bare repo inside the fixture's own .git
# (.git/lib.git, as fx-ops' origin), reached by relative URLs: ./.git/lib.git in .gitmodules and the parent's config,
# ../.git/lib.git as the submodule's origin; git's file transport is allowed for the add and the pulls alone (-c,
# never exported nor written to a config). Checked here, also on a moved copy: the commits, the WIP move and the
# submodule's log; no scratch path anywhere in the fixture (the submodule's reflog, which names it, is dropped).
submodules_fixture() {
  local dir="$1"
  mkdir -p "$dir" "$dir.home"
  (
    cd "$dir"
    unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
      GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME \
      GIT_PROTOCOL_FROM_USER GIT_ALLOW_PROTOCOL
    export HOME="$dir.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
    export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
    export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
    export GIT_CONFIG_COUNT=2 \
      GIT_CONFIG_KEY_0=commit.gpgSign GIT_CONFIG_VALUE_0=false \
      GIT_CONFIG_KEY_1=gc.auto GIT_CONFIG_VALUE_1=0
    # Fixed, increasing dates: one hour per commit after the conflicts fixture's.
    local t=1767315600 lib="$dir.home/lib"
    commit() {
      t=$((t + 3600))
      GIT_AUTHOR_DATE="$t +0000" GIT_COMMITTER_DATE="$t +0000" git commit -q "$@"
    }
    # lib version <n>: lib.txt "v<n>", committed in the scratch lib and pushed to the fixture's .git/lib.git.
    lib_version() {
      printf 'v%s\n' "$1" >"$lib/lib.txt"
      git -C "$lib" add lib.txt
      t=$((t + 3600))
      GIT_AUTHOR_DATE="$t +0000" GIT_COMMITTER_DATE="$t +0000" git -C "$lib" commit -q -m "lib v$1"
      git -C "$lib" push -q "$dir/.git/lib.git" main
    }
    sub_pull() { git -c protocol.file.allow=always -C sub pull -q --ff-only origin main; }
    git init -q
    git symbolic-ref HEAD refs/heads/main
    git config user.name "Histq QA"
    git config user.email "qa@histq.invalid"
    git config core.autocrlf false
    printf '# Submodules fixture\n\nsub moves 2 commits in the last commit and 1 more in the working tree.\n' >README.md
    git add README.md
    commit -m "Add the submodules fixture"
    git init -q --bare .git/lib.git
    git -C .git/lib.git symbolic-ref HEAD refs/heads/main
    git init -q "$lib"
    git -C "$lib" symbolic-ref HEAD refs/heads/main
    lib_version 1
    git -c protocol.file.allow=always submodule add -q ./.git/lib.git sub
    # Relative URLs only (git wrote this folder's path into both configs): the zip works wherever it is unpacked.
    git config submodule.sub.url ./.git/lib.git
    git -C sub config remote.origin.url ../.git/lib.git
    git -C sub config core.autocrlf false
    commit -m "Add the sub submodule"
    lib_version 2
    lib_version 3
    sub_pull
    git add sub
    commit -m "Move sub to lib v3"
    lib_version 4
    sub_pull
    # The submodule clone's reflog and fetch notes name this scratch folder: not kept (nothing reads them).
    rm -rf .git/modules/sub/logs .git/modules/sub/FETCH_HEAD .git/modules/sub/ORIG_HEAD
    local v1 v3 v4 log status sub_status
    v1="$(git rev-parse 'HEAD~1:sub')"
    v3="$(git rev-parse 'HEAD:sub')"
    v4="$(git -C sub rev-parse HEAD)"
    log="$(git log --format=%s | tr '\n' ';')"
    [ "$log" = "Move sub to lib v3;Add the sub submodule;Add the submodules fixture;" ] \
      || die "fx-submodules: unexpected log: $log"
    [ "$(git -C .git/lib.git log --format=%s main | tr '\n' ';')" = "lib v4;lib v3;lib v2;lib v1;" ] \
      || die "fx-submodules: lib.git does not hold lib v1 to v4"
    [ "$(git -C sub log --format=%s -1)" = "lib v4" ] || die "fx-submodules: sub is not on lib v4"
    [ "$(git -C sub rev-list --count "$v1..$v3")" = 2 ] || die "fx-submodules: the commit does not move sub 2 commits"
    [ "$(git -C sub rev-list --count "$v3..$v4")" = 1 ] || die "fx-submodules: the working tree does not move sub 1 commit"
    status="$(git status --porcelain)"
    [ "$status" = " M sub" ] || die "fx-submodules: unexpected status: $status"
    sub_status="$(git submodule status)"
    [ "$sub_status" = "+$v4 sub (heads/main)" ] || die "fx-submodules: unexpected submodule status: $sub_status"
    [ -z "$(git config --get protocol.file.allow; git -C sub config --get protocol.file.allow)" ] \
      || die "fx-submodules: protocol.file.allow was written to a config"
    # Git writes the folder's physical path (/private/var/... on macOS), mktemp's may differ (a // or a link).
    ! grep -rqsF -e "$dir" -e "$(pwd -P)" . || die "fx-submodules: a scratch path is in the fixture"
    # A moved copy (its own folder, as the VM's unzip): the same submodule state and the submodule's own log.
    cp -R "$dir" "$dir.home/moved"
    cd "$dir.home/moved"
    [ "$(git submodule status)" = "$sub_status" ] || die "fx-submodules: the moved copy's submodule status differs"
    [ "$(git -C sub log --format=%s -1)" = "lib v4" ] || die "fx-submodules: the moved copy's sub log differs"
    [ "$(git status --porcelain)" = "$status" ] || die "fx-submodules: the moved copy's status differs"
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

# The Python both leak checkers below share (QA_LEAK_PATTERNS from leak_patterns): leak_names(text) and
# decode(bytes), the text of a file in UTF-8, plus its UTF-16 reading when it has a UTF-16 BOM or NUL bytes.
leak_py='
import codecs
import os
import re

LEAKS = [(name, re.compile(rx)) for name, rx in
         (line.split(" ", 1) for line in os.environ["QA_LEAK_PATTERNS"].splitlines() if line)]


def leak_names(text):
    return sorted({name for name, rx in LEAKS if rx.search(text)})


def decode(data):
    if data.startswith(codecs.BOM_UTF16_LE) or data.startswith(codecs.BOM_UTF16_BE):
        return data.decode("utf-16", errors="replace")
    text = data.decode("utf-8-sig", errors="replace")
    if b"\x00" in data:
        text += "\n" + data.decode("utf-16-le", errors="replace") + "\n" + data[1:].decode("utf-16-le", errors="replace")
    return text
'

# leak-grep <file|dir>...: the leak patterns in every file (a folder: every file under it); LEAK <file>: <name> per
# hit, never the text; exits 1 on a hit, an unreadable file or no file scanned, 2 on bad arguments or a missing path.
leak_grep() {
  [ $# -ge 1 ] || usage
  local path
  for path in "$@"; do
    [ -e "$path" ] || { echo "qa-data: no such file or folder: $path" >&2; exit 2; }
  done
  { printf '%s\n' "$leak_py"; cat <<'PY'; } | QA_LEAK_PATTERNS="$leak_patterns" python3 -I - "$@"
import sys


def v(value):
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


files = []
for arg in sys.argv[1:]:
    if os.path.isdir(arg):
        for root, dirs, names in os.walk(arg):
            dirs.sort()
            files.extend(os.path.join(root, name) for name in sorted(names))
    else:
        files.append(arg)
hits = scanned = 0
for path in files:
    try:
        with open(path, "rb") as f:
            data = f.read()
    except OSError as error:
        print(f"FAIL  {v(path)}: not read ({type(error).__name__})")
        hits += 1
        continue
    scanned += 1
    for name in leak_names(decode(data)):
        print(f"LEAK  {v(path)}: {name}")
        hits += 1
if scanned == 0:
    print("FAIL  no file scanned")
    hits += 1
print(f"leak-grep: {'FAIL' if hits else 'clean'}, {scanned} file(s) scanned")
sys.exit(1 if hits else 0)
PY
}

check_signin() {
  [ $# -eq 1 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  { printf '%s\n' "$leak_py"; cat <<'PY'; } | QA_LEAK_PATTERNS="$leak_patterns" python3 -I - "$1"
import json
import sys

path = sys.argv[1]
with open(path, "rb") as f:
    raw = decode(f.read())
try:
    probe = json.loads(raw)
except ValueError as error:
    probe = error
leaks = leak_names(raw)
failed = False
MISSING = object()


def v(value):
    """A VM value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def show(value):
    """A value as graded: a boolean, a number or null as JSON, "missing", else only its type (never free text)."""
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return type(value).__name__


def grade(passed, label, /, **fields):
    global failed
    detail = "  ".join(f"{key} {show(value)}" for key, value in fields.items())
    print(f"{'PASS' if passed else 'FAIL'}  {label}" + (f": {detail}" if detail else ""))
    failed |= not passed


def count(value):
    return isinstance(value, int) and not isinstance(value, bool)


if not isinstance(probe, dict):
    print(f"FAIL  {v(path)} is a JSON object: {type(probe).__name__}")
    grade(not leaks, "no leak-grep pattern in the file" + (": " + ", ".join(leaks) if leaks else ""))
    print("check-signin: FAIL")
    sys.exit(1)

get = lambda key, obj=probe: obj.get(key, MISSING) if isinstance(obj, dict) else MISSING
requests = get("requests")
word = re.compile(r"^[A-Za-z][A-Za-z0-9-]{0,63}$")

# INFO first; free text (the error, routes, links, login) only when the file holds no leak.
print(f"INFO  kind: {v(get('kind')) if word.match(str(get('kind'))) else show(get('kind'))}  "
      f"failedStep: {v(get('failedStep')) if word.match(str(get('failedStep'))) else show(get('failedStep'))}  "
      f"tokenLength: {show(get('tokenLength'))}")
steps = get("steps") if isinstance(get("steps"), list) else []
print("INFO  steps: " + (", ".join(
    f"{v(step.get('id')) if word.match(str(step.get('id'))) else '?'} {show(step.get('ms'))} ms"
    for step in steps if isinstance(step, dict)) or "none"))
print("INFO  requests: " + "  ".join(f"{key} {show(get(key, requests))}" for key in
                                     ("answered", "notFound", "refused", "bypassed", "nonStub", "observed", "foreignToken")))
if leaks:
    print("INFO  error, routes, recorded links and login withheld: the file holds a leak-grep pattern")
else:
    if get("error") not in (MISSING, None):
        print(f"INFO  error: {v(get('error'))}")
    routes = get("routes", requests)
    for route, n in sorted(routes.items()) if isinstance(routes, dict) else []:
        print(f"INFO  route {v(route)}: {show(n)}")
    recorded = get("browserRecorded") if isinstance(get("browserRecorded"), list) else []
    hosts = [re.sub(r"^([a-z]+://[^/?#]*).*$", r"\1", str(url), flags=re.S) for url in recorded]
    print(f"INFO  browserRecorded: {len(recorded)}" + (f" ({', '.join(v(h) for h in hosts)})" if hosts else ""))
    print(f"INFO  accountLogin: {v(get('accountLogin')) if word.match(str(get('accountLogin'))) else show(get('accountLogin'))}")

gitlab = get("kind") == "gitlab"
azure = get("kind") == "azure"
# The kind's host and verification page (GitHub's lines as before; GitLab's from M8 task 12.3; Azure DevOps has no
# device code, M8 task 16.3).
account_host, device_page = ("gitlab.com", "gitlab.com/oauth/device") if gitlab else ("github.com", "github.com/login/device")
if azure:
    account_host, device_page = "dev.azure.com", None
grade(get("refused") is False, "not refused (a hosting stub flag and -HistqStateDir on)", refused=get("refused"))
grade(get("ok") is True and count(get("exit")) and get("exit") == 0, "ok, exit 0", ok=get("ok"), exit=get("exit"))
grade(get("probeIdIsPersistent") is False, "the probe seeded its own random profile id, not the persistent one",
      probeIdIsPersistent=get("probeIdIsPersistent"))
grade(count(get("ownTargetsBefore")) and get("ownTargetsBefore") == 0, "none of the probe id's targets before",
      ownTargetsBefore=get("ownTargetsBefore"))
for key, label in ((() if azure else (("userCodeShown", "the device code shown"),
                                     ("openRecorded", f"Open {device_page} recorded by BrowserLaunch")))
                   + (("signedIn", "signed in: the dialog closed, the account on the profile"),
                   ("tokenReadable", "the token reads back through HostingTokens"),
                   ("tokenIsStubToken", "the token is the stub's"),
                   ("ownTargetListed", f"the probe's {account_host} target listed"),
                   ("paneTokenStored", "the pane's token row says Stored"))):
    grade(get(key) is True, label, **{key: get(key)})
grade(get("disconnectError") is False, "Disconnect showed no error", disconnectError=get("disconnectError"))
grade(count(get("ownTargetsAfter")) and get("ownTargetsAfter") == 0 and get("ownTokenAfter") is False
      and get("ownOAuthAfter") is False, "the probe's own targets gone from Credential Manager",
      ownTargetsAfter=get("ownTargetsAfter"), ownTokenAfter=get("ownTokenAfter"), ownOAuthAfter=get("ownOAuthAfter"))
before, after = get("persistentPresentBefore"), get("persistentPresentAfter")
grade(isinstance(before, bool) and isinstance(after, bool) and (not before or after)
      and get("persistentUnchanged") is True, "the persistent profile's target untouched",
      persistentPresentBefore=before, persistentPresentAfter=after, persistentUnchanged=get("persistentUnchanged"))
# cleanupWin32Error is null on a clean exit, and null fields are left out of the file.
grade(count(get("cleanupDeleted")) and get("cleanupDeleted") == 0 and get("cleanupWin32Error") in (MISSING, None),
      "the final DeleteProfile found nothing left",
      cleanupDeleted=get("cleanupDeleted"), cleanupWin32Error=None if get("cleanupWin32Error") is MISSING
      else get("cleanupWin32Error"))
grade(isinstance(requests, dict) and count(get("answered", requests)) and get("answered", requests) > 0,
      "the stub answered", answered=get("answered", requests))
zero = ("nonStub", "bypassed", "refused", "foreignToken")
grade(isinstance(requests, dict) and all(count(get(key, requests)) and get(key, requests) == 0 for key in zero),
      "no request outside the stub, bypassed, refused or with a foreign token",
      **{key: get(key, requests) for key in zero})
grade(count(get("browserLaunched")) and get("browserLaunched") == 0, "no browser launched",
      browserLaunched=get("browserLaunched"))
grade(all(count(get(key)) and get(key) == 0 for key in ("avatarRequests", "webViewRequests")),
      "no avatar or WebView2 request", avatarRequests=get("avatarRequests"), webViewRequests=get("webViewRequests"))
if gitlab:
    # GitLab (M8 task 12.3): the device flow and the token checks on the stub's gitlab.com only.
    routes = get("routes", requests)
    routes = routes if isinstance(routes, dict) else {}
    hosts = {str(route).split(" ", 1)[-1].split("/", 1)[0] for route in routes}
    grade(len(routes) > 0 and hosts == {"gitlab.com"}, "every answered route on gitlab.com",
          routes=len(routes), otherHosts=len(hosts - {"gitlab.com"}))
    flow = {route: routes.get(route, 0) for route in
            ("POST gitlab.com/oauth/authorize_device", "POST gitlab.com/oauth/token", "GET gitlab.com/api/v4/user")}
    grade(all(count(n) for n in flow.values()) and flow["POST gitlab.com/oauth/authorize_device"] >= 1
          and flow["POST gitlab.com/oauth/token"] >= 2 and flow["GET gitlab.com/api/v4/user"] >= 2,
          "the device flow on the stub (a code, a pending poll, the token) and two GET /api/v4/user checks",
          authorizeDevice=flow["POST gitlab.com/oauth/authorize_device"], token=flow["POST gitlab.com/oauth/token"],
          user=flow["GET gitlab.com/api/v4/user"])
    recorded = get("browserRecorded") if isinstance(get("browserRecorded"), list) else []
    grade(len(recorded) > 0 and all(str(url) == "https://gitlab.com/oauth/device" for url in recorded),
          "the only recorded link is https://gitlab.com/oauth/device (no code in it)", recorded=len(recorded))
if azure:
    # Azure DevOps (M8 task 16.3): Sign in with Microsoft through the loopback on the stub, no device code, no browser.
    routes = get("routes", requests)
    routes = routes if isinstance(routes, dict) else {}
    token_route = "POST login.microsoftonline.com/organizations/oauth2/v2.0/token"
    profile_route = "GET app.vssps.visualstudio.com/_apis/profile/profiles/me"
    accounts_route = "GET app.vssps.visualstudio.com/_apis/accounts"
    allowed = {"dev.azure.com", "app.vssps.visualstudio.com"}
    hosts = {str(route).split(" ", 1)[-1].split("/", 1)[0] for route in routes}
    grade(len(routes) > 0 and all(host in allowed or str(route) == token_route
                                  for route, host in ((r, str(r).split(" ", 1)[-1].split("/", 1)[0]) for r in routes)),
          "every answered route on the stub's hosts (login.microsoftonline.com: the token route alone)",
          routes=len(routes), otherHosts=len(hosts - allowed - {"login.microsoftonline.com"}))
    flow = {route: routes.get(route, 0) for route in (token_route, profile_route, accounts_route)}
    grade(all(count(n) for n in flow.values()) and flow[token_route] == 2 and flow[profile_route] >= 2
          and flow[accounts_route] >= 1,
          "the code exchange and one renewal on the token route, the dialog's and the pane's profile reads, the "
          "organizations read", token=flow[token_route], profile=flow[profile_route], accounts=flow[accounts_route])
    authorize = get("authorize")
    keys = ("endpoint", "clientId", "responseCode", "loopbackRedirect", "state", "s256Challenge", "scopes")
    grade(get("authorizeRecorded") is True and isinstance(authorize, dict)
          and all(get(key, authorize) is True for key in keys) and get("callbackStatus", authorize) == 200,
          "authorize: the URL recorded (no browser), read by the stub's authorize step (Microsoft's endpoint, the "
          "client id, a code response, a http://localhost redirect, state, S256, the scopes), the listener answered 200",
          authorizeRecorded=get("authorizeRecorded"), callbackStatus=get("callbackStatus", authorize),
          **{key: get(key, authorize) for key in keys})
    recorded = get("browserRecorded") if isinstance(get("browserRecorded"), list) else []
    grade(len(recorded) > 0 and all(str(url) == "https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize"
                                    for url in recorded),
          "the only recorded link is Microsoft's authorize page without its query (no state, challenge or port)",
          recorded=len(recorded), withQuery=sum(1 for url in recorded if "?" in str(url) or "#" in str(url)))
    token_bytes = get("tokenBytes")
    grade(count(token_bytes) and token_bytes > 2560 and count(get("tokenRecords")) and get("tokenRecords") >= 2,
          "the token is over one Credential Manager blob and stored in parts (its #n records seen by name)",
          tokenBytes=token_bytes, tokenRecords=get("tokenRecords"))
    grade(get("oauthRecord") is True and get("oauthRefresh") is True and count(get("oauthRecords"))
          and get("oauthRecords") >= 1, "the #oauth record read back with its refresh token",
          oauthRecord=get("oauthRecord"), oauthRefresh=get("oauthRefresh"), oauthRecords=get("oauthRecords"))
    grade(get("organizations") == 1, "the account's row lists its organizations (the stub's one)",
          organizations=get("organizations"))
    grade(all(get(key) is True for key in ("renewed", "refreshRotated", "tokenAfterRenewIsStubToken")),
          "one renewal through the refresher: the refresh token rotated, the token still the stub's",
          renewed=get("renewed"), refreshRotated=get("refreshRotated"),
          tokenAfterRenewIsStubToken=get("tokenAfterRenewIsStubToken"))
    grade(count(get("ownRecordsAfter")) and get("ownRecordsAfter") == 0,
          "no record of the probe id left after Disconnect (parts and #oauth included)",
          ownRecordsAfter=get("ownRecordsAfter"))
grade(not leaks, "no leak-grep pattern in the file" + (": " + ", ".join(leaks) if leaks else ""))
print("check-signin: FAIL" if failed else "check-signin: PASS")
sys.exit(1 if failed else 0)
PY
}

# check-ai <probe-dir> [--typed <query>]: grades a -HistqAI test|load-models|save-key|custom-key-origin run (QaAIRun in
# windows/src/Histq.App/Debug/QaAIRun.cs; M9 gate V1), a result card run (generate|improve-message|squash-message|
# pr-describe, QaAICardRun; M9 task 9.6), a conflict run (QaAIConflictRun; M9 task 10.4) or a Catch Up or Ask AI run
# (catch-up|catch-up-selection|ask-ai, QaAIChatHookRun; M9 task 11.4) or a pull request AI run (pr-resolve-ai|
# pr-explain, QaAIPrRun; M11 task 13.1): <probe-dir>/ai.json (or Probes/ai.json) and ai.log.
# The pull request AI runs (on the GitHub stub, the -HistqPrRun stub runs' host; fixture and exact launch lines in
# pr-stub-repo's header, `qa-data.sh pr-stub-repo | head -60`): pr-resolve-ai passes when #1 showed conflicts, Resolve
# with AI's seam clicked, the merge stopped on 3 conflicts with the head branch checked out and long.txt (the first UU
# or AA conflict) opened, Suggest All started by itself and answered every region, nothing was applied (no AI Apply, the
# file's bytes unchanged), ai.log holds "click pr-resolve-ai" and the session's "resolve pr 1 ai stopped <n>";
# pr-explain when the header's AI menu listed Explain and Add to AI Chat, both on, Explain ran and its chat turn
# finished; both when every AI request reached the AI stub and every HostingHttp request the GitHub stub. A refused run (no stub, no state dir, no
# -HistqGitHubStub YES or no -HistqKeychain memory) passes as a refusal with exit 2 and nothing run.
check_ai() {
  local dir="" typed="" setting=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --typed)
        [ $# -ge 2 ] || usage
        typed="$2"
        shift 2
        ;;
      --setting)
        [ $# -ge 2 ] || usage
        [[ "$2" =~ ^[a-z][a-z_]{0,63}$ ]] || usage
        setting="$2"
        shift 2
        ;;
      -*) usage ;;
      *)
        [ -z "$dir" ] || usage
        dir="$1"
        shift
        ;;
    esac
  done
  [ -n "$dir" ] || usage
  [ -d "$dir" ] || die "no such folder: $dir"
  { printf '%s\n' "$leak_py"; cat <<'PY'; } | QA_LEAK_PATTERNS="$leak_patterns" python3 -I - "$dir" "$typed" "$setting"
import json
import sys

folder, typed, expected_setting = sys.argv[1], sys.argv[2], sys.argv[3]
failed = False
MISSING = object()


def v(value):
    """A VM value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def show(value):
    """A value as graded: a boolean, a number or null as JSON, "missing", else only its type (never free text)."""
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return type(value).__name__


def grade(passed, label, /, **fields):
    global failed
    detail = "  ".join(f"{key} {show(value)}" for key, value in fields.items())
    print(f"{'PASS' if passed else 'FAIL'}  {label}" + (f": {detail}" if detail else ""))
    failed |= not passed


def count(value):
    return isinstance(value, int) and not isinstance(value, bool)


def read(*names):
    for name in names:
        path = os.path.join(folder, *name.split("/"))
        if os.path.isfile(path):
            with open(path, "rb") as f:
                return path, decode(f.read())
    return None, None


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def grade_card():
    """A result card run (generate, improve-message, squash-message, pr-describe; QaAICardRun): see the header."""
    target, log_name = CARD_HOOKS[hook]
    options = get("options") if isinstance(get("options"), list) else []
    close = next((o for o in ("close-tab", "close-window") if o in options), None)
    cards = [c for c in get("cards") if isinstance(c, dict)] if isinstance(get("cards"), list) else []
    action, applied = get("action"), get("applied")
    print("INFO  card run: target " + (v(get("target")) if word.match(str(get("target"))) else show(get("target")))
          + f"  options {', '.join(v(o) for o in options if word.match(str(o))) or 'none'}  cards {len(cards)}"
          + f"  answerStreams {show(get('answerStreams'))}  stoppedStreams {show(get('stoppedStreams'))}"
          + f"  endedBy {v(get('endedBy')) if word.match(str(get('endedBy'))) else show(get('endedBy'))}")
    for index, c in enumerate(cards, 1):
        print(f"INFO  card {index}: " + "  ".join(f"{key} {show(c.get(key, MISSING)) if key != 'outcome' else v(c.get(key))}"
              for key in ("skeletonAtShown", "skeletonFrame", "clickToFrameMs", "skeletonAtFrame", "firstWordsMs",
                          "outcome", "answerLength")))
    grade(get("target") == target, f"the target is {target}", target=get("target") == target)
    grade(get("stateDirMode") is True and get("memoryKeychain") is True,
          "a -HistqStateDir run with -HistqKeychain memory", stateDirMode=get("stateDirMode"),
          memoryKeychain=get("memoryKeychain"))
    grade(get("failedStep") is MISSING or get("failedStep") is None, "no failed step", failedStep=get("failedStep"))
    grade(get("clicked") is True and len(cards) >= 1, "the seam clicked and the card opened",
          clicked=get("clicked"), cards=len(cards))
    grade(all(c.get("logName") == log_name for c in cards) and len(cards) >= 1, f"every card is the {log_name} job",
          same=all(c.get("logName") == log_name for c in cards))
    grade(log is not None, "ai.log read", aiLog=log is not None)
    grade(f"click {hook}" in log_lines, "ai.log: click <hook>", click=f"click {hook}" in log_lines)
    first = cards[0] if cards else {}
    grade(first.get("skeletonAtShown") is True, "the card's skeleton in the click's call",
          skeletonAtShown=first.get("skeletonAtShown", MISSING))
    stub_lines = [line for line in log_lines if line.startswith("stub request ")]
    if close:
        grade(isinstance(action, dict) and action.get("option") == close and action.get("done") is True
              and action.get("cardClosed") is True and action.get("phase") == "preparing",
              f"{close} done in the card's shown call, the card closed with its job still preparing",
              option=isinstance(action, dict) and action.get("option") == close,
              done=action.get("done", MISSING) if isinstance(action, dict) else MISSING,
              cardClosed=action.get("cardClosed", MISSING) if isinstance(action, dict) else MISSING,
              preparing=isinstance(action, dict) and action.get("phase") == "preparing")
        grade(f"{close} {log_name} phase preparing" in log_lines, f"ai.log: {close} {log_name} phase preparing")
        grade(isinstance(requests, dict) and get("ai", requests) == 0 and get("stubAnswered", requests) == 0
              and not stub_lines, "nothing sent (as on the Mac: no stub request after the close)",
              ai=get("ai", requests), stubAnswered=get("stubAnswered", requests), stubRequests=len(stub_lines))
        if close == "close-window":
            grade(get("windowClosed") is True, "the window closed", windowClosed=get("windowClosed"))
        return
    grade(isinstance(requests, dict) and count(get("stubAnswered", requests)) and get("stubAnswered", requests) > 0
          and get("ai", requests) == get("stubAnswered", requests),
          "the stub answered every AI request", ai=get("ai", requests), stubAnswered=get("stubAnswered", requests))
    grade(bool(stub_lines), "ai.log: the stub answered (stub request)", stubRequest=len(stub_lines))
    grade(count(first.get("skeletonFrame")) and 1 <= first.get("skeletonFrame") <= 2
          and first.get("skeletonAtFrame") is True and number(first.get("clickToFrameMs")),
          "the card's skeleton drawn by the click's second frame (skeletonFrame <= 2, skeletonAtFrame, clickToFrameMs)",
          skeletonFrame=first.get("skeletonFrame", MISSING), skeletonAtFrame=first.get("skeletonAtFrame", MISSING),
          clickToFrameMs=first.get("clickToFrameMs", MISSING))
    grade(number(first.get("firstWordsMs")) and count(first.get("firstWordsLength")) and first.get("firstWordsLength") > 0,
          "the first words timed", firstWordsMs=first.get("firstWordsMs", MISSING),
          firstWordsLength=first.get("firstWordsLength", MISSING))
    if "cancel" in options:
        grade(isinstance(action, dict) and action.get("option") == "cancel" and action.get("done") is True
              and action.get("cardClosed") is True, "cancel pressed while the answer streamed, the card closed",
              done=action.get("done", MISSING) if isinstance(action, dict) else MISSING,
              cardClosed=action.get("cardClosed", MISSING) if isinstance(action, dict) else MISSING)
        grade(first.get("outcome") == "cancelled", "the card cancelled", cancelled=first.get("outcome") == "cancelled")
        chars = [re.match(rf"^cancel {re.escape(log_name)} after reply chars (\d+)$", line) for line in log_lines]
        grade(any(m and int(m.group(1)) > 0 for m in chars), f"ai.log: cancel {log_name} after reply chars n (n > 0)",
              logged=any(bool(m) for m in chars))
        return
    grade(len(cards) >= 1 and all(c.get("outcome") == "finished" for c in cards), "every card finished",
          finished=sum(1 for c in cards if c.get("outcome") == "finished"), cards=len(cards))
    finished = [line for line in log_lines if re.match(rf"^finished {re.escape(log_name)} chars \d+ first-line ", line)]
    grade(len(finished) == len(cards) and len(cards) >= 1, f"ai.log: finished {log_name} once per card",
          lines=len(finished), cards=len(cards))
    if "regenerate" in options:
        grade(get("regenerated") is True and len(cards) >= 2, "regenerate ran the job again in a new card",
              regenerated=get("regenerated"), cards=len(cards))
        grade("regenerate" in log_lines, "ai.log: regenerate", logged="regenerate" in log_lines)
        grade(isinstance(requests, dict) and count(get("stubAnswered", requests)) and get("stubAnswered", requests) >= 2,
              "a request per card", stubAnswered=get("stubAnswered", requests))
    if hook == "generate" and "amend" in options:
        grade("amend on" in log_lines, "ai.log: amend on (Amend turned on before the click)")
    if "apply" in options:
        a = applied if isinstance(applied, dict) else {}
        form = target != "commit-box"
        grade(a.get("done") is True and a.get("landed") is True and a.get("cardClosed") is True,
              "Apply landed in the target and closed the card", done=a.get("done", MISSING),
              landed=a.get("landed", MISSING), cardClosed=a.get("cardClosed", MISSING))
        grade(a.get("formOpen") is form, "the form under the card " + ("stays open" if form else "(none)"),
              formOpen=a.get("formOpen", MISSING))
        if target == "reword-row":
            grade(a.get("rowIsReword") is True and a.get("messageMatches") is True
                  and count(a.get("messageLength")) and a.get("messageLength") > 0,
                  "the reword row's new message is the answer", rowIsReword=a.get("rowIsReword", MISSING),
                  messageMatches=a.get("messageMatches", MISSING), messageLength=a.get("messageLength", MISSING))
        else:
            grade(a.get("summaryMatches") is True and a.get("descriptionMatches") is True
                  and count(a.get("summaryLength")) and a.get("summaryLength") > 0 and count(a.get("descriptionLength"))
                  and (a.get("descriptionLength") > 0 or a.get("summaryOnly") is True),
                  "the summary (title) and the description are the answer's, as Apply splits it",
                  summaryMatches=a.get("summaryMatches", MISSING), descriptionMatches=a.get("descriptionMatches", MISSING),
                  summaryLength=a.get("summaryLength", MISSING), descriptionLength=a.get("descriptionLength", MISSING))
        if hook == "generate":
            grade(a.get("amend") is ("amend" in options), "the job's Amend as the run asked",
                  amend=a.get("amend", MISSING))
        grade(f"apply {log_name} error none card-open false" in log_lines,
              f"ai.log: apply {log_name} error none card-open false")
        grade(f"form-open {log_name} {'true' if form else 'false'}" in log_lines,
              f"ai.log: form-open {log_name} {'true' if form else 'false'}")
        if target == "commit-box":
            grade(any(line.startswith("commit-box summary ") for line in log_lines), "ai.log: commit-box summary ...")


EXCLUDED = "This file is excluded by .aiignore"


def ints(value):
    return isinstance(value, list) and all(count(item) for item in value)


def swift_list(values):
    """A list of numbers as Swift prints an array: [1, 3]."""
    return "[" + ", ".join(str(value) for value in values) + "]"


def grade_conflict():
    """A conflict editor run (resolve, resolve-all, explain-conflict; QaAIConflictRun): see the header."""
    options = get("options") if isinstance(get("options"), list) else []
    close = next((o for o in ("close-tab", "close-window") if o in options), None)
    excluded = "excluded" in options
    dicts = lambda key: get(key) if isinstance(get(key), dict) else {}
    card, batch, chat, applied, undone, action = (dicts(key) for key in ("card", "batch", "chat", "applied", "undone", "action"))
    buttons = [b for b in get("buttons") if isinstance(b, dict)] if isinstance(get("buttons"), list) else []
    region_records = [r for r in batch.get("regionRecords", []) if isinstance(r, dict)] \
        if isinstance(batch.get("regionRecords"), list) else []
    turns = [t for t in chat.get("turns", []) if isinstance(t, dict)] if isinstance(chat.get("turns"), list) else []
    at_open = get("unresolvedAtOpen")
    print(f"INFO  conflict run: options {', '.join(v(o) for o in options if word.match(str(o))) or 'none'}"
          + f"  aiIgnore {v(get('aiIgnore')) if word.match(str(get('aiIgnore'))) else show(get('aiIgnore'))}"
          + f"  regions {show(get('regions'))}  unresolvedAtOpen {show(at_open)}  loadMs {show(get('loadMs'))}"
          + f"  endedBy {v(get('endedBy')) if word.match(str(get('endedBy'))) else show(get('endedBy'))}")
    grade(get("target") == "conflict", "the target is conflict", target=get("target") == "conflict")
    grade(get("stateDirMode") is True and get("memoryKeychain") is True,
          "a -HistqStateDir run with -HistqKeychain memory", stateDirMode=get("stateDirMode"),
          memoryKeychain=get("memoryKeychain"))
    grade(get("failedStep") is MISSING or get("failedStep") is None, "no failed step", failedStep=get("failedStep"))
    grade(get("conflictRunGiven") is True and get("conflictOpened") is True and get("utf8") is True
          and count(get("regions")) and get("regions") > 0 and count(at_open) and 0 < at_open <= get("regions"),
          "the -HistqConflictRun conflict opened (a UTF-8 line merge with unresolved conflicts)",
          conflictOpened=get("conflictOpened"), regions=get("regions"), unresolvedAtOpen=at_open)
    grade(get("excluded") is excluded, "the probe's excluded flag is the run's option", excluded=get("excluded"))
    grade(log is not None, "ai.log read", aiLog=log is not None)
    stub_lines = [line for line in log_lines if line.startswith("stub request ")]
    nothing_sent = isinstance(requests, dict) and get("ai", requests) == 0 and get("stubAnswered", requests) == 0 \
        and not stub_lines
    if excluded:
        grade(get("aiIgnore") == "excluded", "the file's .aiignore state: excluded", excluded=get("aiIgnore") == "excluded")
        seams = sorted(str(b.get("seam")) for b in buttons)
        grade(seams == ["explain-conflict", "resolve", "resolve-all"]
              and all(b.get("shown") is True and b.get("enabled") is False and b.get("reason") == EXCLUDED for b in buttons),
              f"the three AI buttons shown off with \"{EXCLUDED}\"", buttons=len(buttons),
              off=sum(1 for b in buttons if b.get("shown") is True and b.get("enabled") is False),
              reason=sum(1 for b in buttons if b.get("reason") == EXCLUDED))
        grade(get("clicked") is False and f"click {hook}" not in log_lines, "the seam never clicked (no click <hook>)",
              clicked=get("clicked"))
        grade(f"unavailable {hook}: {EXCLUDED}" in log_lines, f"ai.log: unavailable <hook>: {EXCLUDED}")
        grade(get("bypassed") is True and f"bypass {hook}" in log_lines, "asked through the session (ai.log: bypass <hook>)",
              bypassed=get("bypassed"))
        grade(nothing_sent, "nothing sent", ai=get("ai", requests), stubAnswered=get("stubAnswered", requests),
              stubRequests=len(stub_lines))
        if hook == "resolve":
            grade(card.get("outcome") == "failed" and EXCLUDED in str(card.get("error")),
                  "the card failed with the .aiignore error", failed=card.get("outcome") == "failed")
            grade(any(line.startswith("failed resolution: ") and EXCLUDED in line for line in log_lines),
                  "ai.log: failed resolution: <the .aiignore error>")
        elif hook == "resolve-all":
            targets = batch.get("targets")
            grade(batch.get("finished") is True and count(targets) and targets > 0 and batch.get("ok") == 0
                  and batch.get("failed") == targets and len(region_records) == targets
                  and all(r.get("outcome") == "failed" and EXCLUDED in str(r.get("error")) for r in region_records),
                  "every region failed with the .aiignore error", finished=batch.get("finished", MISSING),
                  targets=batch.get("targets", MISSING), ok=batch.get("ok", MISSING), failed=batch.get("failed", MISSING))
            grade(f"batch finished ok=0 failed={targets}" in log_lines, "ai.log: batch finished ok=0 failed=<targets>")
        else:
            grade(len(turns) >= 1 and all(t.get("outcome") == "failed" and EXCLUDED in str(t.get("error")) for t in turns),
                  "the chat turn failed with the .aiignore error", turns=len(turns))
            grade(any(line.startswith("chat failed ai explain-conflict: ") and EXCLUDED in line for line in log_lines),
                  "ai.log: chat failed ai explain-conflict: <the .aiignore error>")
        grade(get("unchanged") is True and get("diskUnchanged") is True,
              "the conflict unchanged (Output, its unresolved count, the file on disk)", unchanged=get("unchanged"),
              diskUnchanged=get("diskUnchanged"))
        return
    grade(get("aiIgnore") == "allowed", "the file's .aiignore state: allowed", allowed=get("aiIgnore") == "allowed")
    grade(get("clicked") is True and f"click {hook}" in log_lines, "the seam clicked (ai.log: click <hook>)",
          clicked=get("clicked"))
    grade(not any(line.startswith("bypass ") for line in log_lines), "no bypass")
    if close:
        if hook == "resolve":
            line_ok = f"{close} resolution phase preparing" in log_lines
            label = f"{close} resolution phase preparing"
        elif hook == "resolve-all":
            started = [re.match(rf"^{close} resolve-all started (\d+) of (\d+)$", line) for line in log_lines]
            started = [m for m in started if m]
            line_ok = len(started) == 1 and int(started[0].group(2)) == at_open and int(started[0].group(1)) <= at_open
            label = f"{close} resolve-all started <n> of <unresolvedAtOpen>"
        else:
            line_ok = f"{close} chat explain-conflict generating true" in log_lines
            label = f"{close} chat explain-conflict generating true"
        grade(line_ok, f"ai.log: {label}")
        grade(action.get("option") == close and action.get("done") is True and action.get("closed") is True,
              f"{close} done, what it closed gone", option=action.get("option") == close,
              done=action.get("done", MISSING), closed=action.get("closed", MISSING))
        grade(nothing_sent, f"nothing sent (as on the Mac: no stub request after the close)",
              ai=get("ai", requests), stubAnswered=get("stubAnswered", requests), stubRequests=len(stub_lines))
        if close == "close-window":
            grade(get("windowClosed") is True, "the window closed", windowClosed=get("windowClosed"))
        return
    answered = get("stubAnswered", requests)
    grade(isinstance(requests, dict) and count(answered) and answered > 0 and get("ai", requests) == answered and stub_lines,
          "the stub answered every AI request (stub request lines)", ai=get("ai", requests), stubAnswered=answered,
          stubRequests=len(stub_lines))
    if hook == "resolve":
        grade(card.get("outcome") == "finished" and card.get("answerIsSides") is True and count(card.get("reasonLength"))
              and card.get("reasonLength") > 0 and count(card.get("answerLength")) and card.get("answerLength") > 0,
              "the card finished: a reason, then side A then side B with LF breaks",
              finished=card.get("outcome") == "finished", answerIsSides=card.get("answerIsSides", MISSING),
              reasonLength=card.get("reasonLength", MISSING))
        finished = [line for line in log_lines
                    if re.match(r'^finished resolution chars \d+ first-line ".*" reason ".+"$', line)]
        grade(len(finished) == 1, "ai.log: finished resolution chars <n> first-line \"...\" reason \"...\" (once)",
              lines=len(finished))
        grade(answered == 1, "one request (the region)", stubAnswered=answered)
        if "apply" in options:
            regions = applied.get("regions")
            grade(applied.get("done") is True and applied.get("landed") is True and applied.get("cardClosed") is True
                  and applied.get("outputMatches") is True and ints(regions) and len(regions) == 1
                  and applied.get("sessionRegions") == regions and applied.get("sessionRefused") is False
                  and applied.get("changedRegions") == regions and applied.get("unresolvedBefore") == at_open
                  and count(at_open) and applied.get("unresolvedAfter") == at_open - 1,
                  "Apply replaced the region's Output only (one region resolved), the card closed",
                  done=applied.get("done", MISSING), landed=applied.get("landed", MISSING),
                  cardClosed=applied.get("cardClosed", MISSING), outputMatches=applied.get("outputMatches", MISSING),
                  unresolvedBefore=applied.get("unresolvedBefore", MISSING),
                  unresolvedAfter=applied.get("unresolvedAfter", MISSING))
            grade(applied.get("dirty") is True and get("diskUnchanged") is True,
                  "not saved: the editor dirty, the file on disk as at open", dirty=applied.get("dirty", MISSING),
                  diskUnchanged=get("diskUnchanged"))
            grade("apply resolution error none card-open false" in log_lines,
                  "ai.log: apply resolution error none card-open false")
            grade("form-open resolution false" in log_lines, "ai.log: form-open resolution false")
            lines = [re.match(r'^resolution conflict (\d+) region (\d+) manual-regions \[([\d, ]*)\] '
                              r'changed-regions \[([\d, ]*)\] unresolved (\d+)->(\d+) line-break ".*" output ".*"$', line)
                     for line in log_lines]
            lines = [m for m in lines if m]
            m = lines[0] if len(lines) == 1 else None
            grade(m is not None and ints(regions) and len(regions) == 1 and int(m.group(2)) == regions[0]
                  and m.group(4) == str(regions[0]) and str(regions[0]) in m.group(3).split(", ")
                  and count(at_open) and int(m.group(5)) == at_open and int(m.group(6)) == at_open - 1,
                  "ai.log: resolution conflict <k> region <r> manual-regions [...] changed-regions [<r>] unresolved "
                  "<a>-><a - 1> line-break ... output ...", lines=len(lines))
    elif hook == "resolve-all":
        targets = batch.get("targets")
        grade(count(targets) and targets == at_open and len(region_records) == targets,
              "the batch asks every unresolved region", targets=targets, unresolvedAtOpen=at_open)
        grade(batch.get("finished") is True and batch.get("ok") == targets and batch.get("failed") == 0
              and all(r.get("outcome") == "finished" and r.get("answerIsSides") is True and count(r.get("reasonLength"))
                      and r.get("reasonLength") > 0 for r in region_records),
              "every region finished: a reason, then side A then side B with LF breaks",
              finished=batch.get("finished", MISSING), ok=batch.get("ok", MISSING), failed=batch.get("failed", MISSING))
        grade(f"batch finished ok={targets} failed=0" in log_lines, "ai.log: batch finished ok=<targets> failed=0")
        grade(answered == targets, "one request per region", stubAnswered=answered, targets=targets)
        if "apply" in options:
            regions = applied.get("regions")
            expected = sorted(r.get("region") for r in region_records if count(r.get("region")) or r.get("region") == 0)
            grade(applied.get("done") is True and applied.get("landed") is True and applied.get("cardClosed") is True
                  and applied.get("outputMatches") is True and ints(regions) and regions == expected and len(regions) > 0
                  and applied.get("sessionRegions") == regions and applied.get("sessionRefused") is False
                  and applied.get("unresolvedBefore") == at_open and applied.get("unresolvedAfter") == 0,
                  "Apply N replaced every region's Output in one step (none left unresolved), the card closed",
                  done=applied.get("done", MISSING), landed=applied.get("landed", MISSING),
                  cardClosed=applied.get("cardClosed", MISSING), outputMatches=applied.get("outputMatches", MISSING),
                  unresolvedAfter=applied.get("unresolvedAfter", MISSING))
            grade(ints(regions) and f"apply-batch regions {swift_list(regions)} error none" in log_lines,
                  "ai.log: apply-batch regions [...] error none")
        if "undo" in options:
            grade(undone.get("available") is True and undone.get("done") is True and undone.get("unresolvedBefore") == 0
                  and undone.get("unresolvedAfter") == at_open and undone.get("backToStart") is True
                  and undone.get("outputRestored") is True and undone.get("sessionBefore") == 0
                  and undone.get("sessionAfter") == at_open,
                  "Undo AI put Output back as it was at open", done=undone.get("done", MISSING),
                  backToStart=undone.get("backToStart", MISSING), outputRestored=undone.get("outputRestored", MISSING))
            grade(count(at_open) and f"unresolved 0->{at_open}" in log_lines and "undo unavailable" not in log_lines,
                  "ai.log: unresolved 0-><unresolvedAtOpen> (back to the start)")
        grade(get("diskUnchanged") is True, "not saved: the file on disk as at open", diskUnchanged=get("diskUnchanged"))
    else:
        first = turns[0] if turns else {}
        grade(chat.get("opened") is True and chat.get("started") is True and first.get("outcome") == "finished"
              and first.get("logName") == "explain-conflict" and count(first.get("replyLength"))
              and first.get("replyLength") > 0, "the chat opened on the conflict and its turn finished",
              opened=chat.get("opened", MISSING), turns=len(turns), finished=first.get("outcome") == "finished")
        grade(any((m := re.match(r"^chat finished ai explain-conflict chars (\d+)$", line)) and int(m.group(1)) > 0
                  for line in log_lines), "ai.log: chat finished ai explain-conflict chars <n> (n > 0)")
        grade(get("unchanged") is True and get("diskUnchanged") is True,
              "nothing written (Output, its unresolved count and the file on disk as at open)",
              unchanged=get("unchanged"), diskUnchanged=get("diskUnchanged"))


CHAT_TARGETS = {"catch-up": "catch-up", "catch-up-selection": "selection", "ask-ai": "toast"}
CATCH_UP_LINE = re.compile(r"^catch-up commits=(\d+) bytes=(\d+) tokens=(\d+)$")


def grade_chat_hook():
    """A chat hook run (catch-up, catch-up-selection, ask-ai; QaAIChatHookRun): see the header."""
    options = get("options") if isinstance(get("options"), list) else []
    escape = hook == "catch-up" and "escape" in options
    dicts = lambda key, obj=None: (lambda value: value if isinstance(value, dict) else {})(
        (obj if obj is not None else probe).get(key))
    catch_up, action, ask, chat = (dicts(key) for key in ("catchUp", "action", "askAI", "chat"))
    turns = [t for t in chat.get("turns", []) if isinstance(t, dict)] if isinstance(chat.get("turns"), list) else []
    actions = catch_up.get("actions") if isinstance(catch_up.get("actions"), list) else []
    print(f"INFO  chat hook run: target {v(get('target')) if word.match(str(get('target'))) else show(get('target'))}"
          + f"  options {', '.join(v(o) for o in options if word.match(str(o))) or 'none'}  turns {len(turns)}"
          + f"  answerStreams {show(get('answerStreams'))}"
          + f"  endedBy {v(get('endedBy')) if word.match(str(get('endedBy'))) else show(get('endedBy'))}")
    grade(get("target") == CHAT_TARGETS[hook], f"the target is {CHAT_TARGETS[hook]}",
          target=get("target") == CHAT_TARGETS[hook])
    grade(get("stateDirMode") is True and get("memoryKeychain") is True,
          "a -HistqStateDir run with -HistqKeychain memory", stateDirMode=get("stateDirMode"),
          memoryKeychain=get("memoryKeychain"))
    grade(get("failedStep") is MISSING or get("failedStep") is None, "no failed step", failedStep=get("failedStep"))
    allowed = {"catch-up": {"escape"}, "ask-ai": {"typed"}}.get(hook, set())
    grade(all(o in allowed for o in options), "the options are the hook's (catch-up: escape; ask-ai: typed; the others"
          " none)", options=len(options))
    grade(log is not None, "ai.log read", aiLog=log is not None)
    stub_lines = [line for line in log_lines if line.startswith("stub request ")]
    catch_lines = [m for m in (CATCH_UP_LINE.match(line) for line in log_lines) if m]
    nothing_sent = isinstance(requests, dict) and get("ai", requests) == 0 and get("stubAnswered", requests) == 0 \
        and not stub_lines
    if escape:
        grade(catch_up.get("shown") is True and catch_up.get("sheetClosed") is True and catch_up.get("cardGone") is True,
              "the sheet showed, then Escape closed it", shown=catch_up.get("shown", MISSING),
              sheetClosed=catch_up.get("sheetClosed", MISSING), cardGone=catch_up.get("cardGone", MISSING))
        grade(action.get("option") == "escape" and action.get("done") is True and action.get("buildingAtEscape") is True,
              "Escape pressed while the first build ran", option=action.get("option") == "escape",
              done=action.get("done", MISSING), buildingAtEscape=action.get("buildingAtEscape", MISSING))
        grade("escape catch-up building true" in log_lines, "ai.log: escape catch-up building true")
        grade(get("clicked") is False and "click catch-up" not in log_lines and not catch_lines
              and catch_up.get("sent") is None and "summarize" not in actions,
              "Summarize never pressed (no click catch-up, no catch-up commits= line, nothing sent by the sheet)",
              clicked=get("clicked"), lines=len(catch_lines))
        grade(not turns and chat.get("started") is not True, "no chat turn", turns=len(turns),
              started=chat.get("started", MISSING))
        grade(nothing_sent, "nothing sent", ai=get("ai", requests), stubAnswered=get("stubAnswered", requests),
              stubRequests=len(stub_lines))
        return
    answered = get("stubAnswered", requests)
    grade(get("clicked") is True and f"click {hook}" in log_lines, "the seam clicked (ai.log: click <hook>)",
          clicked=get("clicked"))
    grade(isinstance(requests, dict) and count(answered) and answered > 0 and get("ai", requests) == answered and stub_lines,
          "the stub answered every AI request (stub request lines)", ai=get("ai", requests), stubAnswered=answered,
          stubRequests=len(stub_lines))
    log_name = "ask-ai" if hook == "ask-ai" else "catch-up"
    first = turns[0] if turns else {}
    grade(chat.get("opened") is True and first.get("outcome") == "finished" and first.get("logName") == log_name
          and count(first.get("replyLength")) and first.get("replyLength") > 0,
          f"the chat opened and its {log_name} turn finished", opened=chat.get("opened", MISSING), turns=len(turns),
          finished=first.get("outcome") == "finished")
    grade(any((m := re.match(rf"^chat finished ai {log_name} chars (\d+)$", line)) and int(m.group(1)) > 0
              for line in log_lines), f"ai.log: chat finished ai {log_name} chars <n> (n > 0)")
    if hook == "ask-ai":
        failure, clicked = dicts("firstFailure", ask), dicts("clicked", ask)
        # typed: text typed into the box while the commit ran, so the message is not put back and goes with Ask AI.
        typed = "typed" in options
        word_typed = "true" if typed else "false"
        grade(ask.get("failuresBefore") == 0 and ask.get("seamTakenBeforeCommit") is False,
              "no failure toast before the commit (the commit's is the run's first)",
              failuresBefore=ask.get("failuresBefore", MISSING), seamTaken=ask.get("seamTakenBeforeCommit", MISSING))
        grade(ask.get("typed") is typed and ("typed while the commit ran" in log_lines) is typed,
              f"text typed into the box while the commit ran: {word_typed} (ai.log)", typed=ask.get("typed", MISSING))
        grade(ask.get("commitOk") is False and "commit ok false" in log_lines,
              "the commit failed (the fixture's pre-commit hook; ai.log: commit ok false)",
              commitOk=ask.get("commitOk", MISSING))
        grade(ask.get("putBack") is (not typed) and ask.get("typedKept") is typed
              and f"box put-back {'false' if typed else 'true'}" in log_lines,
              "the box kept the typed text, not the message (ai.log: box put-back false)" if typed
              else "the message went back into the empty box (ai.log: box put-back true)",
              putBack=ask.get("putBack", MISSING), typedKept=ask.get("typedKept", MISSING))
        grade(failure.get("titleIsCommitFailed") is True and failure.get("hasAskAI") is True
              and failure.get("commitMessage") is typed,
              "the first failure after the commit: \"Commit failed\" with Ask AI, "
              + ("the commit's message attached (not put back)" if typed else "no commit message (put back)"),
              titleIsCommitFailed=failure.get("titleIsCommitFailed", MISSING), hasAskAI=failure.get("hasAskAI", MISSING),
              commitMessage=failure.get("commitMessage", MISSING))
        grade(failure.get("messageRedacted") is True and failure.get("messageTokenShape") is False
              and failure.get("messageUserInfo") is False and count(failure.get("messageLength"))
              and failure.get("messageLength") > 0,
              "its message: the hook's output redacted (a [redacted] mark, no token shape, no URL userinfo)",
              messageRedacted=failure.get("messageRedacted", MISSING),
              messageTokenShape=failure.get("messageTokenShape", MISSING),
              messageUserInfo=failure.get("messageUserInfo", MISSING), messageLength=failure.get("messageLength", MISSING))
        grade(clicked.get("titleLength") == len("Commit") and clicked.get("commitMessage") is typed
              and clicked.get("afterCommit") is True and clicked.get("sameSession") is True,
              "Ask AI clicked on the commit's toast (title \"Commit\", "
              + ("its message attached)" if typed else "no commit message)"),
              titleLength=clicked.get("titleLength", MISSING), commitMessage=clicked.get("commitMessage", MISSING),
              afterCommit=clicked.get("afterCommit", MISSING))
        grade(f"ask-ai clicked title-length 6 commit-message {word_typed}" in log_lines,
              f"ai.log: ask-ai clicked title-length 6 commit-message {word_typed}")
        return
    expected = 3 if hook == "catch-up" else 2
    ready, sent = dicts("ready", catch_up), dicts("sent", catch_up)
    grade(catch_up.get("shown") is True and catch_up.get("candidates") == expected and catch_up.get("includesHead") is True,
          f"the sheet opened on {expected} commits, HEAD's among them", shown=catch_up.get("shown", MISSING),
          candidates=catch_up.get("candidates", MISSING), includesHead=catch_up.get("includesHead", MISSING))
    if hook == "catch-up":
        grade(catch_up.get("fromRow") == 3 and "open catch-up above row 3" in log_lines,
              "Catch Up From Here on the log's row 3 (ai.log: open catch-up above row 3)",
              fromRow=catch_up.get("fromRow", MISSING))
    else:
        grade(catch_up.get("selected") == 2, "2 commits selected (HEAD and its parent)",
              selected=catch_up.get("selected", MISSING))
    grade(count(catch_up.get("builds")) and catch_up.get("builds") >= 1 and catch_up.get("buildErrors") == 0,
          "the sheet's build finished without an error", builds=catch_up.get("builds", MISSING),
          buildErrors=catch_up.get("buildErrors", MISSING))
    m = catch_lines[0] if len(catch_lines) == 1 else None
    grade(m is not None and int(m.group(1)) == expected and int(m.group(1)) == ready.get("commits")
          and int(m.group(2)) == ready.get("bytes") and int(m.group(3)) == ready.get("tokens")
          and int(m.group(2)) > 0 and int(m.group(3)) > 0,
          f"ai.log: catch-up commits={expected} bytes=<b> tokens=<t> once, as Summarize was ready to send (b, t > 0)",
          lines=len(catch_lines), readyCommits=ready.get("commits", MISSING))
    grade(bool(sent) and all(sent.get(key) == ready.get(key) for key in ("commits", "bytes", "tokens")),
          "Summarize sent what it was ready to send", sent=bool(sent))
    grade("summarize" in actions and catch_up.get("sheetClosed") is True and catch_up.get("cardGone") is True,
          "Summarize pressed, the sheet closed", summarize="summarize" in actions,
          sheetClosed=catch_up.get("sheetClosed", MISSING), cardGone=catch_up.get("cardGone", MISSING))

# The AI chat's settings catalog (windows/src/Histq.App/AI/Chat/AISettingsCatalog.cs; keep in sync): each id's Settings
# page and whether it is locked (shown, never changed). The provider rows' group follows the active provider; Base URL has
# a row only for the custom server.
CATALOG = {
    "default_profile": ("general", True), "pull": ("general", False), "uncommitted_changes": ("general", False),
    "fetch_automatically": ("general", False), "prune_on_fetch": ("general", False),
    "update_submodules_automatically": ("general", False),
    "operation_toasts": ("general", False), "external_merge_tool": ("general", True),
    "git_executable": ("general", True),
    "tab_position": ("appearance", False), "default_tab_icon": ("appearance", False),
    "default_icon_color": ("appearance", False), "panel_layout": ("appearance", False),
    "card_borders": ("appearance", False), "commit_avatars": ("appearance", False),
    "date_format": ("appearance", False), "row_height": ("appearance", False), "text_size": ("appearance", False),
    "commit_order": ("appearance", False), "lane_colors": ("appearance", False),
    "fade_other_worktrees": ("appearance", False), "commit_message_column": ("appearance", False),
    "author_column": ("appearance", False), "time_column": ("appearance", False),
    "file_list_layout": ("appearance", False), "file_sizes": ("appearance", False),
    "commit_box": ("appearance", False), "staged_card": ("appearance", False),
    "diff_default_view": ("appearance", False), "ignore_whitespace": ("appearance", False),
    "code_font_size": ("appearance", False), "wrap_long_lines": ("appearance", False),
    "show_ai_features": ("ai", False), "active_provider": ("ai", True),
    "base_url": ("ai", True), "api_key": ("ai", True), "model": ("ai", True), "explanations_language": ("ai", False),
    "commit_messages_language": ("ai", False), "summary_only": ("ai", False),
    "commit_messages_instructions": ("ai", True), "explanations_instructions": ("ai", True),
    "read_repository": ("ai", True), "catch_up_warning": ("ai", False),
    "conflict_resolution_instructions": ("ai", True), "pull_requests_instructions": ("ai", True),
    "terminal_font": ("terminal", False), "terminal_font_size": ("terminal", False),
    "terminal_cursor": ("terminal", False), "terminal_scrollback": ("terminal", False),
    "terminal_bold_text": ("terminal", False), "open_terminal_with_each_new_tab": ("terminal", False),
    "terminal_shell": ("terminal", True),
    "profiles": ("profiles", True), "ssh": ("ssh", True), "integrations": ("integrations", True),
    "keyboard_shortcuts": ("shortcuts", True),
}
# The preference each changeable row writes (Preferences.cs PrefKey names), for the apply runs' keysChanged.
PREF_KEYS = {"fetch_automatically": "autoFetchMinutes", "prune_on_fetch": "pruneOnFetch", "operation_toasts": "toastLevel",
             "pull": "pullMode", "uncommitted_changes": "autoStash",
             "update_submodules_automatically": "autoUpdateSubmodules", "tab_position": "tabPosition",
             "default_tab_icon": "defaultTabEmoji", "default_icon_color": "defaultTabIconColor",
             "panel_layout": "layoutPreset", "card_borders": "cardBorders", "date_format": "dateFormat",
             "row_height": "rowDensity", "text_size": "textSize", "commit_order": "commitOrder",
             "lane_colors": "laneColors", "fade_other_worktrees": "graphFadeOtherWorktrees",
             "commit_message_column": "graphShowMessage", "author_column": "graphShowAuthor",
             "time_column": "graphShowDate", "file_list_layout": "fileListMode", "file_sizes": "showFileSizes",
             "commit_box": "commitBoxPosition", "staged_card": "stagedPosition", "diff_default_view": "diffDefaultMode",
             "ignore_whitespace": "diffIgnoreWhitespace", "code_font_size": "codeFontSize",
             "wrap_long_lines": "diffWrapLines",
             "commit_avatars": "avatarMode", "show_ai_features": "aiShowFeatures",
             "explanations_language": "aiResponseLanguage", "commit_messages_language": "aiCommitLanguage",
             "summary_only": "aiCommitSummaryOnly", "catch_up_warning": "aiCatchUpWarnTokens",
             "terminal_font": "terminalFontName", "terminal_font_size": "terminalFontSize",
             "terminal_cursor": "terminalCursor", "terminal_scrollback": "terminalScrollback",
             "terminal_bold_text": "terminalBoldText", "open_terminal_with_each_new_tab": "terminalOpenWithNewTab"}
# Whole pages: Settings reveals them at the page (not flashed); every other row (with a row tag) at its row, flashed.
PAGE_ROWS = ("profiles", "ssh", "integrations", "keyboard_shortcuts")
SETTINGS_TOOLS = ("get_settings", "propose_setting_change", "show_setting")
SETTING_ID = re.compile(r"^[a-z][a-z_]{0,63}$")
SETTING_VALUE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")


def grade_setting_card():
    """A setting card run (QaAISettingCardRun, -HistqAIChatCard): see the header."""
    options = get("options") if isinstance(get("options"), list) else []
    dicts = lambda key, obj=None: (lambda value: value if isinstance(value, dict) else {})(
        (obj if obj is not None else probe).get(key))
    proposal, action, applied, refused, cancelled, reveal, values, chat = (
        dicts(key) for key in ("proposal", "action", "applied", "applyRefused", "cancelled", "reveal", "values", "chat"))
    turns = [t for t in chat.get("turns", []) if isinstance(t, dict)] if isinstance(chat.get("turns"), list) else []
    before = values.get("before") if isinstance(values.get("before"), dict) else {}
    after = values.get("after") if isinstance(values.get("after"), dict) else {}
    changed = values.get("changed") if isinstance(values.get("changed"), list) else None
    keys_changed = values.get("keysChanged") if isinstance(values.get("keysChanged"), list) else None
    # The probe leaves out what is null: a missing key is "none".
    absent = lambda key: get(key) in (MISSING, None)
    card = options[0] if len(options) == 1 and options[0] in ("apply", "cancel", "show") else None
    pid = proposal.get("id")
    shown_id = lambda value: value if isinstance(value, str) and SETTING_ID.match(value) else show(value)
    print(f"INFO  setting card run: action {card or 'none'}  proposal {shown_id(pid)}"
          + f"  state {v(proposal.get('state')) if word.match(str(proposal.get('state'))) else show(proposal.get('state'))}"
          + f"  locked {show(proposal.get('locked', MISSING))}  entries {show(get('settingEntries'))}"
          + f"  changed {', '.join(shown_id(each) for each in changed) if changed else 'none'}"
          + f"  stateAfter {v(get('stateAfter')) if word.match(str(get('stateAfter'))) else show(get('stateAfter'))}"
          + f"  reveal level {v(reveal.get('level')) if word.match(str(reveal.get('level'))) else show(reveal.get('level', MISSING))}")
    written = values.get("writtenKeys") if isinstance(values.get("writtenKeys"), list) else []
    print(f"INFO  preference writes after the action: {show(values.get('writesAfterAction', MISSING))}"
          + f" ({', '.join(v(each) for each in written if word.match(str(each))) or 'none'}),"
          + f" catalog writes {show(values.get('catalogWrites', MISSING))},"
          + f" keys changed {', '.join(v(each) for each in keys_changed if word.match(str(each))) if keys_changed else 'none'}")
    grade(expected_setting != "", "check-ai --setting <id> given (a setting card run is graded against the row it ran)",
          given=expected_setting != "")
    expected = CATALOG.get(expected_setting)
    grade(expected is not None, "--setting names a catalog row", known=expected is not None)
    pane, locked = expected if expected is not None else (None, None)
    grade(card is not None, "the option is the card's action (apply, cancel or show), alone", options=len(options))
    grade(get("target") == "chat", "the target is chat", target=get("target") == "chat")
    grade(get("stateDirMode") is True and get("memoryKeychain") is True,
          "a -HistqStateDir run with -HistqKeychain memory", stateDirMode=get("stateDirMode"),
          memoryKeychain=get("memoryKeychain"))
    grade(get("failedStep") is MISSING or get("failedStep") is None, "no failed step", failedStep=get("failedStep"))
    grade(log is not None, "ai.log read", aiLog=log is not None)
    answered = get("stubAnswered", requests)
    stub_lines = [line for line in log_lines if line.startswith("stub request ")]
    grade(isinstance(requests, dict) and count(answered) and answered > 0 and get("ai", requests) == answered and stub_lines,
          "the stub answered every AI request (stub request lines)", ai=get("ai", requests), stubAnswered=answered,
          stubRequests=len(stub_lines))
    grade(any(line.startswith("chat-ask ") for line in log_lines), "ai.log: chat-ask")
    tool_lines = [line for line in log_lines if line.startswith("stub tool-call ")]
    tool_names = [(re.match(r"^stub tool-call (\S+)", line) or [None, None])[1] for line in tool_lines]
    grade(len(tool_lines) == 1 and tool_names[0] == "propose_setting_change",
          "ai.log: one stub tool-call, propose_setting_change (no git tool: nothing of the repository read)",
          calls=len(tool_lines), settingsOnly=all(name in SETTINGS_TOOLS for name in tool_names))
    first = turns[0] if turns else {}
    grade(first.get("outcome") == "finished" and first.get("logName") == "chat-send" and count(first.get("replyLength"))
          and first.get("replyLength") > 0 and chat.get("opened") is True,
          "the chat opened and its turn finished with an answer", opened=chat.get("opened", MISSING), turns=len(turns),
          finished=first.get("outcome") == "finished")
    grade(any((m := re.match(r"^chat finished ai chat-send chars (\d+)$", line)) and int(m.group(1)) > 0
              for line in log_lines), "ai.log: chat finished ai chat-send chars <n> (n > 0)")
    grade(get("settingEntries") == 1 and pid == expected_setting and proposal.get("tool") == "propose_setting_change",
          f"one settings entry, the proposal for {expected_setting or '<none>'}", entries=get("settingEntries"),
          sameId=pid == expected_setting, propose=proposal.get("tool") == "propose_setting_change")
    value = proposal.get("value")
    proposed_lines = [line for line in log_lines if line.startswith("setting proposed ")]
    if locked:
        grade(proposal.get("locked") is True and proposal.get("state") == "shown" and value == "?",
              "the locked row's proposal: shown (Open in Settings only), no value Apply would write",
              locked=proposal.get("locked", MISSING), shown=proposal.get("state") == "shown", noValue=value == "?")
        grade(not proposed_lines, "ai.log: no setting proposed line (a locked row is never proposed)",
              lines=len(proposed_lines))
    else:
        valid = isinstance(value, str) and bool(SETTING_VALUE.match(value))
        grade(proposal.get("locked") is False and proposal.get("state") == "proposed" and valid,
              "a proposal waiting for Apply, with a catalog value", locked=proposal.get("locked", MISSING),
              proposed=proposal.get("state") == "proposed", value=valid)
        grade(valid and proposed_lines == [f"setting proposed {pid} {value}"],
              "ai.log: setting proposed <id> <value>, once", lines=len(proposed_lines))
    grade(proposal.get("paneId") == pane, f"the row's Settings page is {pane}", page=proposal.get("paneId") == pane)
    grade(get("clicked") is True and action.get("option") == card and action.get("done") is True,
          f"{card or 'the action'} taken on the proposal, its result came", clicked=get("clicked"),
          option=action.get("option") == card, done=action.get("done", MISSING))
    grade(bool(before) and bool(after) and isinstance(changed, list)
          and all(isinstance(each, str) for each in before.values()) and all(isinstance(each, str) for each in after.values()),
          "the catalog's values read from preferences.json before the ask and after the action",
          before=len(before), after=len(after))
    applied_lines = [line for line in log_lines if line.startswith("setting applied ")]
    refused_lines = [line for line in log_lines if line.startswith("setting apply refused ")]
    cancelled_lines = [line for line in log_lines if line.startswith("setting cancelled ")]
    reveal_lines = [line for line in log_lines if line.startswith("setting reveal ")]
    nothing = changed == [] and keys_changed == [] and values.get("catalogWrites") == 0
    nothing_fields = dict(changed=len(changed) if isinstance(changed, list) else MISSING,
                          keysChanged=len(keys_changed) if isinstance(keys_changed, list) else MISSING,
                          catalogWrites=values.get("catalogWrites", MISSING))
    nothing_label = "nothing written (no row and no preferences.json key changed, no catalog preference write)"
    if card == "apply" and not locked:
        old, new = applied.get("old"), applied.get("new")
        grade(applied.get("id") == expected_setting and new == value and old == before.get(expected_setting)
              and isinstance(old, str) and old != new,
              "Apply wrote the proposed value over the one before", sameId=applied.get("id") == expected_setting,
              newIsProposal=new == value, oldIsBefore=old == before.get(expected_setting), differs=old != new)
        grade(applied.get("landed") is True and applied.get("reread") == new and after.get(expected_setting) == new,
              "preferences.json holds the new value (read back after the write landed)",
              landed=applied.get("landed", MISSING), reread=applied.get("reread") == new)
        grade(changed == [expected_setting] and keys_changed == [PREF_KEYS.get(expected_setting)]
              and count(values.get("catalogWrites")) and values.get("catalogWrites") >= 1,
              "only the proposal's row and its preference changed (a catalog write)",
              changed=len(changed) if isinstance(changed, list) else MISSING,
              keysChanged=len(keys_changed) if isinstance(keys_changed, list) else MISSING,
              catalogWrites=values.get("catalogWrites", MISSING))
        grade(get("stateAfter") == "applied", "the card is applied", applied=get("stateAfter") == "applied")
        grade(applied_lines == [f"setting applied {expected_setting} {old}->{new}"],
              "ai.log: setting applied <id> <old>-><new>, once", lines=len(applied_lines))
        grade(absent("applyRefused") and absent("cancelled") and not refused_lines and not cancelled_lines,
              "no refusal, no cancel")
    elif card == "apply":
        grade(refused.get("id") == expected_setting and refused.get("reason") == "locked" and absent("applied"),
              "Apply on the locked row refused as locked, nothing applied", sameId=refused.get("id") == expected_setting,
              locked=refused.get("reason") == "locked", applied=not absent("applied"))
        grade(nothing, nothing_label, **nothing_fields)
        grade(get("stateAfter") == "shown", "the card still shows the location", shown=get("stateAfter") == "shown")
        grade(refused_lines == [f"setting apply refused {expected_setting}"] and not applied_lines,
              "ai.log: setting apply refused <id>, once; no setting applied", refused=len(refused_lines),
              applied=len(applied_lines))
    elif card == "cancel":
        grade(not locked, "cancel runs on a row that can change (a locked row has no Cancel)", locked=locked)
        grade(cancelled.get("id") == expected_setting and absent("applied") and absent("applyRefused"),
              "Cancel cancelled the proposal, nothing applied", sameId=cancelled.get("id") == expected_setting)
        grade(nothing, nothing_label, **nothing_fields)
        grade(get("stateAfter") == "cancelled", "the card is cancelled", cancelled=get("stateAfter") == "cancelled")
        grade(cancelled_lines == [f"setting cancelled {expected_setting}"] and not applied_lines and not refused_lines,
              "ai.log: setting cancelled <id>, once; no setting applied or refused", cancelled=len(cancelled_lines))
    elif card == "show":
        level = "pane" if expected_setting in PAGE_ROWS else "row"
        path = get("revealPath")
        grade(isinstance(path, str) and path != "" and path == proposal.get("path"),
              "Show in Settings asked for the row's location (its path)", same=path == proposal.get("path"))
        grade(reveal.get("paneId") == pane and reveal.get("paneShown") is True,
              f"Settings shows the {pane} page", page=reveal.get("paneId") == pane, paneShown=reveal.get("paneShown", MISSING))
        grade(reveal.get("level") == level and reveal.get("flashed") is (level == "row")
              and reveal.get("rowId") == (None if level == "pane" else expected_setting),
              f"revealed at the {level} level" + (", the row flashed" if level == "row" else ", nothing flashed"),
              level=reveal.get("level") == level, flashed=reveal.get("flashed", MISSING))
        grade(isinstance(path, str) and reveal_lines == [f"setting reveal {path}"], "ai.log: setting reveal <path>, once",
              lines=len(reveal_lines))
        grade(nothing, nothing_label, **nothing_fields)
        grade(get("stateAfter") == proposal.get("state") and absent("applied") and absent("applyRefused")
              and absent("cancelled") and not applied_lines and not refused_lines and not cancelled_lines,
              "the card unchanged: nothing applied, refused or cancelled", same=get("stateAfter") == proposal.get("state"))


def grade_pr():
    """A pull request AI run (pr-resolve-ai, pr-explain; QaAIPrRun, M11 task 13.1): see the header."""
    grade(get("target") == "pull-request-ai", "the target is pull-request-ai", target=get("target") == "pull-request-ai")
    grade(get("stateDirMode") is True and get("memoryKeychain") is True and get("gitHubStub") is True,
          "a -HistqStateDir run with -HistqKeychain memory and -HistqGitHubStub YES", stateDirMode=get("stateDirMode"),
          memoryKeychain=get("memoryKeychain"), gitHubStub=get("gitHubStub"))
    grade(get("failedStep") in (MISSING, None), "no failed step", failedStep=get("failedStep"))
    grade(get("prOpened") is True and get("clicked") is True, "#1 opened and the hook clicked",
          prOpened=get("prOpened"), clicked=get("clicked"))
    grade(log is not None and f"click {hook}" in log_lines, "ai.log: click <hook>",
          click=log is not None and f"click {hook}" in log_lines)
    stub_requests = sum(1 for line in log_lines if line.startswith("stub request "))
    grade(isinstance(requests, dict) and count(get("stubAnswered", requests)) and get("stubAnswered", requests) > 0
          and get("ai", requests) == get("stubAnswered", requests),
          "the AI stub answered every AI request", ai=get("ai", requests), stubAnswered=get("stubAnswered", requests),
          stubRequestLines=stub_requests)
    if hook == "pr-resolve-ai":
        resolve = get("resolve") if isinstance(get("resolve"), dict) else {}
        batch = get("batch") if isinstance(get("batch"), dict) else {}
        outcome_line = resolve.get("outcome") if isinstance(resolve.get("outcome"), str) else ""
        stopped = re.fullmatch(r"resolve pr 1 ai stopped ([1-9][0-9]*)", outcome_line)
        print(f"INFO  resolve: outcome {v(outcome_line) if stopped else show(resolve.get('outcome', MISSING))}"
              f"  conflicted {show(resolve.get('conflicted', MISSING))}  regions {show(batch.get('regions', MISSING))}"
              f"  ok {show(batch.get('ok', MISSING))}  failed {show(batch.get('failed', MISSING))}"
              f"  shownMs {show(batch.get('shownMs', MISSING))}  finishedMs {show(batch.get('finishedMs', MISSING))}")
        grade(get("conflicts") is True, "#1 shows conflicts (-HistqPRMergeable false)", conflicts=get("conflicts"))
        grade(stopped is not None and outcome_line in log_lines,
              "the merge stopped on conflicts (resolve pr 1 ai stopped <n>, in ai.log too)",
              stopped=stopped is not None, inLog=outcome_line in log_lines)
        grade(resolve.get("onHead") is True and resolve.get("mergeInProgress") is True,
              "the head branch checked out and the merge of the base in progress",
              onHead=resolve.get("onHead", MISSING), mergeInProgress=resolve.get("mergeInProgress", MISSING))
        grade(resolve.get("conflicted") == 3 and resolve.get("openedBothSides") is True
              and resolve.get("openedPath") == "long.txt",
              "the conflict editor opened on long.txt, the first of the 3 conflicts (gone.txt, long.txt, private/x.txt)"
              " both sides still have (pr-stub-repo -Conflict -Canary)",
              conflicted=resolve.get("conflicted", MISSING), openedBothSides=resolve.get("openedBothSides", MISSING),
              openedLong=resolve.get("openedPath") == "long.txt")
        grade(batch.get("shown") is True and batch.get("autoStarted") is True,
              "Suggest All started by itself once the conflict loaded", shown=batch.get("shown", MISSING),
              autoStarted=batch.get("autoStarted", MISSING))
        grade(count(batch.get("regions")) and batch.get("regions") >= 1 and count(batch.get("ok"))
              and batch.get("ok") == batch.get("regions") and batch.get("failed") == 0,
              "every region answered by the stub", regions=batch.get("regions", MISSING), ok=batch.get("ok", MISSING),
              failed=batch.get("failed", MISSING))
        grade(get("applied") is False and get("fileUnchanged") is True,
              "nothing written without the user's Apply (no AI Apply, the file's bytes unchanged)",
              applied=get("applied"), fileUnchanged=get("fileUnchanged"))
    else:
        menu = [item for item in get("menu") if isinstance(item, dict)] if isinstance(get("menu"), list) else []
        titles = [item.get("title") for item in menu]
        chat = get("chat") if isinstance(get("chat"), dict) else {}
        print(f"INFO  menu: {', '.join(v(t) for t in titles if word.match(str(t).replace(' ', '-'))) or 'none'}"
              f"  chat {v(chat.get('logName')) if word.match(str(chat.get('logName'))) else show(chat.get('logName', MISSING))}"
              f"  replyLength {show(chat.get('replyLength', MISSING))}")
        grade(titles == ["Explain", "Add to AI Chat"] and all(item.get("enabled") is True for item in menu),
              "the header's AI menu: Explain and Add to AI Chat, both on", items=len(menu),
              explain="Explain" in titles, add="Add to AI Chat" in titles)
        grade(get("explained") is True and chat.get("outcome") == "finished"
              and count(chat.get("replyLength")) and chat.get("replyLength") > 0,
              "Explain ran and its chat turn finished with an answer", explained=get("explained"),
              finished=chat.get("outcome") == "finished", replyLength=chat.get("replyLength", MISSING))
        grade(get("applied") in (MISSING, False), "nothing applied", applied=get("applied"))


probe_path, raw = read("ai.json", "Probes/ai.json")
log_path, log = read("ai.log")
if raw is None:
    print(f"FAIL  {v(folder)} holds ai.json (or Probes/ai.json)")
    print("check-ai: FAIL")
    sys.exit(1)
try:
    probe = json.loads(raw)
except ValueError as error:
    probe = error
leaks = leak_names(raw)
log_leaks = leak_names(log) if log is not None else []
# The stub's request captures: the ai-bodies folder, else an ai-bodies.zip read in memory (never extracted).
bodies_dir, bodies_zip = os.path.join(folder, "ai-bodies"), os.path.join(folder, "ai-bodies.zip")
body_count, body_leaks, body_error = None, set(), None
if os.path.isdir(bodies_dir):
    body_count = 0
    for root, dirs, names in os.walk(bodies_dir):
        dirs.sort()
        for name in sorted(names):
            try:
                with open(os.path.join(root, name), "rb") as f:
                    body_leaks.update(leak_names(decode(f.read())))
                body_count += 1
            except OSError as error:
                body_error = type(error).__name__
elif os.path.isfile(bodies_zip):
    import zipfile
    body_count = 0
    try:
        with zipfile.ZipFile(bodies_zip) as archive:
            for member in archive.infolist():
                if not member.is_dir():
                    body_leaks.update(leak_names(decode(archive.read(member))))
                    body_count += 1
    except (OSError, zipfile.BadZipFile) as error:
        body_error = type(error).__name__
body_leaks = sorted(body_leaks)
if not isinstance(probe, dict):
    print(f"FAIL  {v(probe_path)} is a JSON object: {type(probe).__name__}")
    grade(not leaks, "no leak-grep pattern in ai.json" + (": " + ", ".join(leaks) if leaks else ""))
    print("check-ai: FAIL")
    sys.exit(1)

get = lambda key, obj=probe: obj.get(key, MISSING) if isinstance(obj, dict) else MISSING
word = re.compile(r"^[A-Za-z][A-Za-z0-9-]{0,63}$")
requests = get("requests")
hook, stub, outcome = get("hook"), get("stubMode"), get("outcome")
log_lines = [line.split(" ", 1)[1] if " " in line else line for line in (log or "").splitlines()]

# INFO first; free text (texts, ids, log lines) only when no file holds a leak.
print("INFO  " + "  ".join(
    f"{key}: {v(get(key)) if word.match(str(get(key))) else show(get(key))}"
    for key in ("hook", "stubMode", "outcome", "provider", "failedStep")))
steps = get("steps") if isinstance(get("steps"), list) else []
print("INFO  steps: " + (", ".join(
    f"{v(step.get('id')) if word.match(str(step.get('id'))) else '?'} {show(step.get('ms'))} ms"
    for step in steps if isinstance(step, dict)) or "none"))
print("INFO  requests: " + "  ".join(f"{key} {show(get(key, requests))}" for key in ("ai", "stubAnswered", "nonStub", "hosting"))
      + f"  clickToFrameMs {show(get('clickToFrameMs'))}  ai.log {'read' if log is not None else 'missing'}")
print("INFO  ai-bodies: " + ("not copied (no ai-bodies folder or ai-bodies.zip): bodies not scanned" if body_count is None
                             else f"{body_count} file(s) scanned" + (" from ai-bodies.zip" if not os.path.isdir(bodies_dir) else "")))
if leaks or log_leaks or body_leaks:
    print("INFO  texts, ids and ai.log withheld: a file holds a leak-grep pattern")
else:
    for key in ("model", "testText", "errorText", "refusal", "error"):
        if get(key) not in (MISSING, None):
            print(f"INFO  {key}: {v(get(key))}")
    if isinstance(get("ids"), list):
        print(f"INFO  ids: {', '.join(v(i) for i in get('ids'))}")
    for line in log_lines[:60]:
        print(f"INFO  ai.log: {v(line)}")

grade(not leaks, "no leak-grep pattern in ai.json" + (": " + ", ".join(leaks) if leaks else ""))
grade(not log_leaks, "no leak-grep pattern in ai.log" + (": " + ", ".join(log_leaks) if log_leaks else ""))
if body_count is not None:
    grade(not body_leaks and body_error is None,
          "no leak-grep pattern in ai-bodies" + (": " + ", ".join(body_leaks) if body_leaks else ""),
          files=body_count, **({"unreadable": body_error} if body_error else {}))
grade(isinstance(requests, dict) and all(count(get(key, requests)) for key in ("ai", "stubAnswered", "nonStub", "hosting")),
      "the request counts recorded", **{key: get(key, requests) for key in ("ai", "stubAnswered", "nonStub", "hosting")})
# The result card's hooks (M9 task 9.6, QaAICardRun): pr-describe runs on the GitHub stub, the only hosting allowed.
CARD_HOOKS = {"generate": ("commit-box", "commit-message"), "improve-message": ("reword-row", "improve-message"),
              "squash-message": ("squash", "squash-message"), "pr-describe": ("pull-request", "pull-request")}
card = hook in CARD_HOOKS
# The conflict editor's hooks (M9 task 10.4, QaAIConflictRun).
CONFLICT_HOOKS = ("resolve", "resolve-all", "explain-conflict")
conflict = hook in CONFLICT_HOOKS
# Catch Up and Ask AI on a failure toast (M9 task 11.4, QaAIChatHookRun).
chat_hook = hook in CHAT_TARGETS
# A chat setting card (M9 task 12.4, QaAISettingCardRun).
setting_card = hook == "setting-card"
if expected_setting and not setting_card:
    grade(False, "--setting is only for a setting card run", hook=hook if hook is MISSING else setting_card)
# The pull request page's AI hooks (M11 task 13.1, QaAIPrRun): on the GitHub stub, the only hosting allowed.
PR_HOOKS = ("pr-resolve-ai", "pr-explain")
pr_run = hook in PR_HOOKS
hosted = (hook == "pr-describe" or pr_run) and get("gitHubStub") is True and get("refused") is not True
grade(isinstance(requests, dict) and get("nonStub", requests) == 0,
      "no AI request outside the stub", nonStub=get("nonStub", requests))
if hosted:
    # Every HostingHttp request reached the GitHub stub (none refused or bypassed, each observed load matched).
    hosting_stub = get("hostingStub")
    grade(isinstance(hosting_stub, dict) and get("nonStub", hosting_stub) == 0
          and count(get("observed", hosting_stub)) and get("observed", hosting_stub) == get("hosting", requests),
          "HostingHttp requests only to the GitHub stub (pr-describe, pr-resolve-ai, pr-explain)", hosting=get("hosting", requests),
          stubNonStub=get("nonStub", hosting_stub), stubObserved=get("observed", hosting_stub),
          stubAnswered=get("answered", hosting_stub))
else:
    grade(isinstance(requests, dict) and get("hosting", requests) == 0, "no HostingHttp request",
          hosting=get("hosting", requests))

stub_on = stub in ("YES", "error")
refused = get("refused")
if not stub_on or refused is True:
    allowed = not stub_on or (hook in ("save-key", "custom-key-origin") and get("memoryKeychain") is False) \
        or (hook == "pr-describe" and get("gitHubStub") is False) \
        or (conflict and get("conflictRunGiven") is False) \
        or (pr_run and (get("gitHubStub") is False or get("memoryKeychain") is False))
    grade(allowed and refused is True and outcome == "refused",
          "refused" + ("" if stub_on else " (no stub: no -HistqAIStub YES|error in a -HistqStateDir run)"),
          stubOn=stub_on, refused=refused, outcomeRefused=outcome == "refused")
    grade(isinstance(get("refusal"), str) and len(get("refusal")) > 0, "the refusal says why", refusal=get("refusal"))
    grade(count(get("exit")) and get("exit") == 2 and get("ok") is not True, "exit 2, not ok", exit=get("exit"), ok=get("ok"))
    grade(isinstance(requests, dict) and get("ai", requests) == 0 and get("stubAnswered", requests) == 0,
          "zero AI requests", ai=get("ai", requests), stubAnswered=get("stubAnswered", requests))
    grade(get("ids") is MISSING and get("testText") is MISSING and get("runningAtClick") is MISSING
          and get("clicked") is not True and get("cards") in (MISSING, None, []),
          "nothing ran (no click, no card, no test text, no model list)")
    print("check-ai: FAIL" if failed else "check-ai: PASS")
    sys.exit(1 if failed else 0)

grade(refused is False, "not refused", refused=refused)
grade(get("ok") is True and count(get("exit")) and get("exit") == 0, "ok, exit 0", ok=get("ok"), exit=get("exit"))
if card:
    grade_card()
    print("check-ai: FAIL" if failed else "check-ai: PASS")
    sys.exit(1 if failed else 0)
if conflict:
    grade_conflict()
    print("check-ai: FAIL" if failed else "check-ai: PASS")
    sys.exit(1 if failed else 0)
if chat_hook:
    grade_chat_hook()
    print("check-ai: FAIL" if failed else "check-ai: PASS")
    sys.exit(1 if failed else 0)
if setting_card:
    grade_setting_card()
    print("check-ai: FAIL" if failed else "check-ai: PASS")
    sys.exit(1 if failed else 0)
if pr_run:
    grade_pr()
    print("check-ai: FAIL" if failed else "check-ai: PASS")
    sys.exit(1 if failed else 0)
grade(hook in ("test", "load-models", "save-key", "custom-key-origin"),
      "the hook is test, load-models, save-key or custom-key-origin",
      hook=hook if hook is MISSING else (hook in ("test", "load-models", "save-key", "custom-key-origin")))
grade(get("stateDirMode") is True and get("memoryKeychain") is True,
      "a -HistqStateDir run with -HistqKeychain memory", stateDirMode=get("stateDirMode"),
      memoryKeychain=get("memoryKeychain"))
grade(isinstance(requests, dict) and count(get("stubAnswered", requests)) and get("stubAnswered", requests) > 0
      and get("ai", requests) == get("stubAnswered", requests),
      "the stub answered every AI request", ai=get("ai", requests), stubAnswered=get("stubAnswered", requests))
grade(get("runningAtClick") is True, "the click's running state set in its own call (the same frame)",
      runningAtClick=get("runningAtClick"))
grade(isinstance(get("clickToFrameMs"), (int, float)) and not isinstance(get("clickToFrameMs"), bool),
      "the click to the next frame timed", clickToFrameMs=get("clickToFrameMs"))
step_ids = [step.get("id") for step in steps if isinstance(step, dict)]
grade("settings" in step_ids and hook in step_ids, "the steps settings and the hook's own",
      settings="settings" in step_ids, hookStep=hook in step_ids)
grade(log is not None, "ai.log read", aiLog=log is not None)
grade(any(line == f"click {hook}" for line in log_lines), "ai.log: click <hook>",
      click=any(line == f"click {hook}" for line in log_lines))
grade(any(line.startswith("stub request ") for line in log_lines), "ai.log: the stub answered (stub request)",
      stubRequest=sum(1 for line in log_lines if line.startswith("stub request ")))
provider = get("provider") if isinstance(get("provider"), str) else ""
error_text = get("errorText") if isinstance(get("errorText"), str) else None

if hook == "test" and stub == "YES":
    text = get("testText") if isinstance(get("testText"), str) else ""
    grade(outcome == "ok" and re.search(r" answered with \S.*\.$", text) is not None,
          "Test Connection answered (testText: <provider> answered with <model>.)",
          ok=outcome == "ok", testText=get("testText"))
    pieces = [re.match(rf"^test-connection ok {re.escape(provider)} pieces (\d+)$", line) for line in log_lines]
    grade(any(m and int(m.group(1)) >= 1 for m in pieces), "ai.log: test-connection ok <provider> pieces n (n >= 1)",
          logged=any(bool(m) for m in pieces))
elif hook == "test":
    grade(outcome == "failed" and error_text is not None and "401" in error_text,
          "Test Connection failed with the stub's 401", failed=outcome == "failed",
          has401=error_text is not None and "401" in error_text)
    grade(any(line.startswith(f"test-connection failed {provider}:") for line in log_lines),
          "ai.log: test-connection failed <provider>")
elif hook == "load-models" and stub == "YES":
    ids = get("ids")
    grade(outcome == "loaded" and ids == ["stub-model-a", "stub-model-b"],
          "Load models listed stub-model-a and stub-model-b", loaded=outcome == "loaded",
          ids=len(ids) if isinstance(ids, list) else ids)
    filters = {f.get("query"): f.get("ids") for f in get("filters") if isinstance(f, dict)} \
        if isinstance(get("filters"), list) else {}
    b, mb = filters.get("b", MISSING), filters.get("model-b", MISSING)
    grade(isinstance(b, list) and len(b) == 2 and b[0] == "stub-model-b",
          "the filter b keeps both, stub-model-b first", kept=len(b) if isinstance(b, list) else b)
    grade(mb == ["stub-model-b"], "the filter model-b narrows to stub-model-b",
          kept=len(mb) if isinstance(mb, list) else mb)
    grade(get("pickerShown") is True and get("pickerTitle") == "2 models", "the picker shows \"2 models\"",
          pickerShown=get("pickerShown"), pickerTitle=get("pickerTitle") == "2 models")
    grade(f"models loaded {provider} 2: stub-model-a,stub-model-b" in log_lines,
          "ai.log: models loaded <provider> 2: stub-model-a,stub-model-b")
    if typed:
        entries = [f for f in get("typedFilters") if isinstance(f, dict)] if isinstance(get("typedFilters"), list) else []
        hit = [f for f in entries if f.get("query") == typed]
        # The pane's own filter on the same query (filters) gives the ids the typed one must show.
        expected = filters.get(typed, MISSING)
        grade(any(isinstance(f.get("ids"), list) and "stub-model-b" in f["ids"]
                  and (expected is MISSING or f["ids"] == expected) for f in hit),
              "the typed filter keeps stub-model-b (the same ids as the probe's filter on that query, when it ran one)",
              typed=len(entries), matching=len(hit), probeFilter=expected is not MISSING)
elif hook == "load-models":
    grade(outcome == "failed" and error_text is not None and "401" in error_text,
          "Load models failed with the stub's 401", failed=outcome == "failed",
          has401=error_text is not None and "401" in error_text)
    grade(any(line.startswith(f"models failed {provider}:") for line in log_lines), "ai.log: models failed <provider>")
elif hook == "save-key" and stub == "YES":
    grade(outcome == "saved", "the key saved", saved=outcome == "saved")
    grade(get("keyStoredBeforeSave") is False and get("keyGoneBeforeSave") is True
          and get("keyFieldClearedAtClick") is True and get("keyStoredAfter") is True and get("keyIsFakeKey") is True,
          "removed first (gone from the memory store), the field cleared at the click, the fake key stored in the memory store",
          keyStoredBeforeSave=get("keyStoredBeforeSave"), keyGoneBeforeSave=get("keyGoneBeforeSave"),
          keyFieldClearedAtClick=get("keyFieldClearedAtClick"), keyStoredAfter=get("keyStoredAfter"),
          keyIsFakeKey=get("keyIsFakeKey"))
    saved_at = next((i for i, line in enumerate(log_lines) if line == f"key saved {provider}"), None)
    listed_at = next((i for i, line in enumerate(log_lines) if line.startswith("list models ")), None)
    grade(saved_at is not None and listed_at is not None and listed_at < saved_at,
          "ai.log: key saved <provider>, after the key was checked (list models)",
          saved=saved_at is not None, checkedFirst=listed_at is not None and saved_at is not None and listed_at < saved_at)
elif hook == "save-key":
    grade(outcome == "notSaved" and error_text is not None and "401" in error_text and get("keyGoneBeforeSave") is True
          and get("keyStoredAfter") is False,
          "the key refused with the stub's 401 and not stored", notSaved=outcome == "notSaved",
          has401=error_text is not None and "401" in error_text, keyGoneBeforeSave=get("keyGoneBeforeSave"),
          keyStoredAfter=get("keyStoredAfter"))
    grade(any(line.startswith(f"key not saved {provider}:") for line in log_lines), "ai.log: key not saved <provider>")
elif hook == "custom-key-origin":
    # Windows-only: the custom key is bound to the origin it was saved for (a.stub.invalid), never sent to another.
    grade(provider == "custom" and outcome == "checked", "the custom provider checked", custom=provider == "custom",
          checked=outcome == "checked")
    grade(get("keyStoredAtFirst") is True and get("keyStoredAtSecond") is False and get("keyBoxShownAtSecond") is True
          and get("removeShownAtSecond") is True and get("keyNoteAtSecond") is True,
          "the key counts at its own origin only; elsewhere the key row shows the box, Remove and a note naming that origin",
          keyStoredAtFirst=get("keyStoredAtFirst"), keyStoredAtSecond=get("keyStoredAtSecond"),
          keyBoxShownAtSecond=get("keyBoxShownAtSecond"), removeShownAtSecond=get("removeShownAtSecond"),
          keyNoteAtSecond=get("keyNoteAtSecond"))
    if stub == "YES":
        grade(get("testAtFirst") == "ok" and get("testAtSecond") == "ok", "Test Connection answered at both origins",
              first=get("testAtFirst") == "ok", second=get("testAtSecond") == "ok")
    sent = [re.match(r"^stub request \S+ ([a-z.]+)/\S* key-header (present|none) ", line) for line in log_lines]
    sent = [(m.group(1), m.group(2)) for m in sent if m]
    first = [header for host, header in sent if host == "a.stub.invalid"]
    second = [header for host, header in sent if host == "b.stub.invalid"]
    grade(first == ["present"] and second == ["none"],
          "ai.log: the key went to a.stub.invalid only, b.stub.invalid got no key header",
          firstRequests=len(first), firstKey=first == ["present"], secondRequests=len(second), secondNoKey=second == ["none"])
    if body_count is not None and os.path.isdir(bodies_dir):
        records = []
        for name in sorted(os.listdir(bodies_dir)):
            try:
                with open(os.path.join(bodies_dir, name), "rb") as f:
                    records.append(json.loads(decode(f.read())))
            except (OSError, ValueError):
                pass
        at = lambda host: [r for r in records if isinstance(r, dict) and r.get("host") == host]
        grade(all(r.get("authHeldFakeKey") is True for r in at("a.stub.invalid")) and len(at("a.stub.invalid")) > 0
              and all(r.get("keyHeader") is False for r in at("b.stub.invalid")) and len(at("b.stub.invalid")) > 0,
              "ai-bodies: the fake key in a.stub.invalid's request, no key header in b.stub.invalid's",
              first=len(at("a.stub.invalid")), second=len(at("b.stub.invalid")))
print("check-ai: FAIL" if failed else "check-ai: PASS")
sys.exit(1 if failed else 0)
PY
}

# ai_fixture_env <home>: the AI fixtures' hermetic git environment (own HOME, no user or system config, a fixed
# identity), exported in the calling subshell.
ai_fixture_env() {
  unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
    GIT_COMMON_DIR GIT_NAMESPACE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_TEMPLATE_DIR XDG_CONFIG_HOME
  export HOME="$1" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
  export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
  export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
  export GIT_CONFIG_COUNT=2 \
    GIT_CONFIG_KEY_0=commit.gpgSign GIT_CONFIG_VALUE_0=false \
    GIT_CONFIG_KEY_1=gc.auto GIT_CONFIG_VALUE_1=0
}

# ai-fixture [--canary] <dir>: the AI chat check's repo (fx-ai.zip, folder ai: 5 commits, hermetic and fixed like
# stash_fixture's), the long answer (ai-long-answer.json) and the custom provider's preferences
# (ai-custom-preferences.json); --canary adds the canary repo (fx-ai-canary.zip), its tool lists and the VM's runs; see
# the header.
ai_fixture() {
  local out="" canary=0 conflict=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --canary)
        canary=1
        shift
        ;;
      --conflict)
        conflict=1
        shift
        ;;
      -*) usage ;;
      *)
        [ -z "$out" ] || usage
        out="$1"
        shift
        ;;
    esac
  done
  [ -n "$out" ] || usage
  # The conflict repo shares the canary repo's canary (one canary.txt for both zips).
  [ "$conflict" = 0 ] || [ "$canary" = 1 ] || usage
  mkdir -p "$out"
  qa_tmp="$(mktemp -d "${TMPDIR:-/tmp}/histq-qa-ai.XXXXXX")"
  local dir="$qa_tmp/fx/ai"
  mkdir -p "$dir" "$dir.home"
  (
    cd "$dir"
    ai_fixture_env "$dir.home"
    git init -q
    git symbolic-ref HEAD refs/heads/main
    git config user.name "Histq QA"
    git config user.email "qa@histq.invalid"
    git config core.autocrlf false
    local when=1767258000
    commit() {
      git add -A
      GIT_AUTHOR_DATE="$when +0000" GIT_COMMITTER_DATE="$when +0000" git commit -q -m "$1"
      when=$((when + 3600))
    }
    printf '# AI fixture\n\nA small repo for the AI chat check.\n' >README.md
    commit "Add the README"
    mkdir -p src
    printf 'def greet(name):\n    return "Hello, " + name\n' >src/greet.py
    commit "Add greet"
    printf 'def greet(name):\n    return f"Hello, {name}!"\n' >src/greet.py
    commit "Use an f-string in greet"
    printf 'from greet import greet\n\nprint(greet("world"))\n' >src/main.py
    commit "Add the entry point"
    printf '# AI fixture\n\nA small repo for the AI chat check.\n\nRun `python src/main.py`.\n' >README.md
    commit "Document how to run it"
    [ "$(git rev-list --count HEAD)" = 5 ] || die "fx-ai: not 5 commits"
    [ -z "$(git status --porcelain --untracked-files=normal)" ] || die "fx-ai: the working tree is not clean"
  )
  rm -rf "$dir.home"
  zip_fixture "$dir" "$out/fx-ai.zip" >/dev/null
  echo "OK $out/fx-ai.zip: folder ai, 5 commits on main, clean"
  # The long answer and the custom provider's preferences, written through .partial files, then leak-grepped.
  python3 -I - "$out/ai-long-answer.json.partial" "$out/ai-long-answer-slow.json.partial" \
    "$out/ai-custom-preferences.json.partial" <<'PY'
import json
import sys

answer_path, slow_path, prefs_path = sys.argv[1:4]
topics = ["greet", "the entry point", "the README", "f-strings", "the history", "the tool rows", "the stream",
          "the code card", "the throttle", "the frame clock"]
parts = [
    "# What changed recently",
    "This long answer comes from the AI stub's answer file, not from a provider. It is long on purpose: the chat "
    "draws it while it streams, so the probe can time the first words, count the text updates per second and look "
    "for the longest gap between two frames while the answer grows.",
    "## Summary",
    "\n".join(f"- Commit {n}: a small change to {topics[n % len(topics)]}, kept short so the list stays readable."
              for n in range(1, 9)),
    "## The code that changed",
    "```python\nfrom greet import greet\n\n\ndef main():\n    for name in (\"world\", \"Histq\", \"reader\"):\n"
    "        print(greet(name))\n\n\nif __name__ == \"__main__\":\n    main()\n```",
]
n = 0
while sum(len(p) + 2 for p in parts) < 9800:
    n += 1
    topic = topics[n % len(topics)]
    parts.append(f"### Note {n}: {topic}")
    parts.append(
        f"Paragraph {n} talks about {topic}. It is plain text with a little **bold** and some *italic* words, and an "
        f"inline `code` span, so every kind of run is drawn while the answer streams. The sentences carry no links and "
        f"no secrets; they only take up room, about the size a model would write when it explains a few commits in "
        f"detail, one after the other, until the answer reaches its length.")
parts.append("That is all: the answer ends here.")
answer = "\n\n".join(parts) + "\n"
assert 9500 <= len(answer) <= 10500, len(answer)
assert "```python\n" in answer and "\n- Commit 1" in answer and answer.startswith("# ")
for path, ms in ((answer_path, "20"), (slow_path, "60")):
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        json.dump({"answer": answer, "chunkMs": ms, "eventsPerChunk": "1"}, f, ensure_ascii=False, indent=2)
        f.write("\n")
with open(prefs_path, "w", encoding="utf-8", newline="\n") as f:
    json.dump({"aiProvider": "custom", "aiCustomBaseURL": "https://stub.invalid/v1",
               "aiModels": {"custom": "stub-model-a"}}, f)
print(f"answer {len(answer)} characters, {n} notes")
PY
  local name
  for name in ai-long-answer ai-long-answer-slow ai-custom-preferences; do
    mv "$out/$name.json.partial" "$out/$name.json"
  done
  leak_grep "$out/ai-long-answer.json" "$out/ai-long-answer-slow.json" "$out/ai-custom-preferences.json" >/dev/null \
    || die "ai-fixture: a leak-grep pattern in the JSON files"
  for name in ai-long-answer ai-long-answer-slow ai-custom-preferences; do
    echo "OK $out/$name.json"
  done
  [ "$canary" = 0 ] || ai_canary_fixture "$out" "$dir" "$conflict"
}

# The fixed sentences of the canary's two ignored files (canary-private.txt, then private/x.txt), one per line: partial
# markers check-ai-canary looks for too, so they are in no other file of the fixture and in no prompt of the app.
ai_canary_sentences='Private notes: never sent to an AI provider.
The second private file: kept out of every AI request.'

# The ask-ai fixture's fake secrets (M9 task 11.4): a GitHub-token-shaped value that is no token (its body spells what it
# is, the rest zeros) and a URL's fake userinfo on a host that can't resolve. Kept in parts, so no whole token is written
# in this file: the fixture's pre-commit hook joins them as it prints them, check-ai-canary joins them to look for them.
# Never printed whole.
askai_token_parts='ghp_ HistqQaFakeToken 00000000000000000000'
askai_user='histqqa'
askai_pass='HistqQaFakePass'
askai_host='askai.invalid'

# ai_canary_fixture <out> <ai repo> <conflict 0|1>: ai-fixture --canary's repo, tool lists and VM runs (see the header);
# with --conflict also the conflict repo (ai_conflict_fixture). The canary goes only to canary.txt under
# ~/Downloads/HistqQA-probes/m9 and into the ignored files; it is never printed.
ai_canary_fixture() {
  local out="$1" base="$2" conflict="$3"
  local probes="$HOME/Downloads/HistqQA-probes/m9"
  local dir="$qa_tmp/fx/ai-canary"
  local value="" attempt first_sentence second_sentence
  first_sentence="${ai_canary_sentences%%$'\n'*}"
  second_sentence="${ai_canary_sentences#*$'\n'}"
  # Its first 8 hex (a partial marker) hold a letter, so no number in a log or a body can match them.
  for attempt in 1 2 3 4 5 6 7 8; do
    value="HISTQ_CANARY_$(python3 -I -c 'import secrets; print(secrets.token_hex(16))')"
    [[ "${value:13:8}" == *[a-f]* ]] && break
  done
  [[ "$value" =~ ^HISTQ_CANARY_[0-9a-f]{32}$ ]] && [[ "${value:13:8}" == *[a-f]* ]] \
    || die "ai-fixture --canary: no canary made"
  cp -R "$base" "$dir"
  mkdir -p "$dir.home"
  (
    cd "$dir"
    ai_fixture_env "$dir.home"
    local when
    when=$(($(git log -1 --format=%ct) + 3600))
    commit() {
      git add -A
      GIT_AUTHOR_DATE="$when +0000" GIT_COMMITTER_DATE="$when +0000" git commit -q -m "$1"
      when=$((when + 3600))
    }
    printf 'canary-private.txt\nprivate/\n' >.aiignore
    commit "Add an .aiignore"
    printf '%s\n%s\n' "$first_sentence" "$value" >canary-private.txt
    mkdir -p private
    printf '%s\n%s\n' "$second_sentence" "$value" >private/x.txt
    printf '# Notes\n\nPublic notes, next to the private ones.\n' >notes.md
    commit "Add the notes"
    # The pull request run (pr-describe, M9 task 9.6): a bare origin inside .git (its relative path is the remote, so it
    # unzips anywhere and nothing leaves the machine) with main and pr-notes, one commit past main that adds a canary
    # line to canary-private.txt next to a visible change of notes.md; no local pr-notes branch (the form's head is
    # origin/pr-notes, its base origin/main). The squash (HEAD~1, HEAD) and the reword row (HEAD from HEAD~1) take HEAD,
    # which adds both ignored files.
    git init -q --bare .git/origin.git
    git --git-dir=.git/origin.git symbolic-ref HEAD refs/heads/main
    git remote add origin .git/origin.git
    git switch -q -c pr-notes
    printf 'pr %s\n' "$value" >>canary-private.txt
    printf '\nA pull request line.\n' >>notes.md
    commit "Extend the notes"
    git switch -q main
    git push -q origin main pr-notes
    git branch -q -D pr-notes
    # The working tree: the canary in a staged and in an unstaged change of canary-private.txt, each next to a visible
    # change (Explain sends nothing when .aiignore leaves out every file).
    printf 'staged %s\n' "$value" >>canary-private.txt
    printf '\nA staged line.\n' >>notes.md
    git add canary-private.txt notes.md
    printf 'unstaged %s\n' "$value" >>canary-private.txt
    printf '\n# An unstaged comment.\n' >>src/main.py
    [ "$(git rev-list --count HEAD)" = 7 ] || die "fx-ai-canary: not 7 commits"
    [ "$(git diff-tree --no-commit-id --name-only -r HEAD | tr '\n' ' ')" = "canary-private.txt notes.md private/x.txt " ] \
      || die "fx-ai-canary: HEAD does not add canary-private.txt, notes.md and private/x.txt"
    [ "$(git show HEAD:.aiignore)" = "$(printf 'canary-private.txt\nprivate/')" ] || die "fx-ai-canary: .aiignore not committed"
    [ "$(git diff --cached --name-only | tr '\n' ' ')" = "canary-private.txt notes.md " ] \
      || die "fx-ai-canary: the staged files are not canary-private.txt and notes.md"
    [ "$(git diff --name-only | tr '\n' ' ')" = "canary-private.txt src/main.py " ] \
      || die "fx-ai-canary: the unstaged files are not canary-private.txt and src/main.py"
    [ "$(git grep -l -F -e "$value" HEAD -- | tr '\n' ' ')" = "HEAD:canary-private.txt HEAD:private/x.txt " ] \
      || die "fx-ai-canary: the canary is not in exactly the two ignored files at HEAD"
    [[ "$(git diff --cached)" == *"+staged $value"* ]] || die "fx-ai-canary: the staged change holds no canary"
    [[ "$(git diff)" == *"+unstaged $value"* ]] || die "fx-ai-canary: the unstaged change holds no canary"
    [[ "$(git log --all --format=%B)" != *"$value"* ]] || die "fx-ai-canary: a commit message holds the canary"
    [ "$(git rev-parse origin/main)" = "$(git rev-parse HEAD)" ] || die "fx-ai-canary: origin/main is not main"
    [ "$(git rev-list --count origin/main..origin/pr-notes)" = 1 ] \
      && [ "$(git rev-list --count origin/pr-notes..origin/main)" = 0 ] \
      || die "fx-ai-canary: origin/pr-notes is not one commit past origin/main"
    [ -z "$(git branch --list pr-notes)" ] || die "fx-ai-canary: a local pr-notes branch"
    [ "$(git diff --name-only origin/main origin/pr-notes | tr '\n' ' ')" = "canary-private.txt notes.md " ] \
      || die "fx-ai-canary: origin/pr-notes does not change canary-private.txt and notes.md"
    [[ "$(git diff origin/main origin/pr-notes -- canary-private.txt)" == *"+pr $value"* ]] \
      || die "fx-ai-canary: the pull request's change holds no canary"
    [ "$(git grep -l -F -e "$value" origin/pr-notes -- | tr '\n' ' ')" \
      = "origin/pr-notes:canary-private.txt origin/pr-notes:private/x.txt " ] \
      || die "fx-ai-canary: the canary is not in exactly the two ignored files on origin/pr-notes"
    [ "$(git diff-tree --no-commit-id --name-only -r HEAD~1 | tr '\n' ' ')" = ".aiignore " ] \
      || die "fx-ai-canary: HEAD~1 does not add .aiignore alone (the squash's other commit)"
    [ -z "$(git ls-files --others --exclude-standard)" ] || die "fx-ai-canary: untracked files"
    # Catch Up From Here on the log's row 3 (M9 task 11.4, m9-11-canary.ps1): a fourth row exists and the three newest
    # commits by date (origin/pr-notes, HEAD, HEAD~1) hold HEAD, which adds canary-private.txt.
    [ "$(git rev-list --all --count)" -gt 3 ] \
      && [[ "$(git log --all --date-order --format=%H -n 3)" == *"$(git rev-parse HEAD)"* ]] \
      || die "fx-ai-canary: HEAD is not among the three newest commits (catch-up's range)"
    # The first 8 hex in no object id, nor in the ids of the changed files as they are now (a diff's index line).
    [[ "$(git cat-file --batch-all-objects --batch-check='%(objectname)'
      git --git-dir=.git/origin.git cat-file --batch-all-objects --batch-check='%(objectname)'
      git hash-object canary-private.txt notes.md src/main.py)" != *"${value:13:8}"* ]] \
      || die "fx-ai-canary: the canary's first 8 hex are in an object id; run ai-fixture --canary again"
  )
  rm -rf "$dir.home"
  zip_fixture "$dir" "$out/fx-ai-canary.zip" >/dev/null
  # The canary and its partial markers in the zip (any case): only in the two ignored files, each sentence in its own
  # (git's objects are compressed; the reflog's commit ids are checked for the first 8 hex too).
  QA_CANARY="$value" QA_CANARY_SENTENCES="$ai_canary_sentences" python3 -I - "$out/fx-ai-canary.zip" <<'PY' \
    || die "ai-fixture --canary: the canary or a partial marker is in another file of the zip"
import os
import sys
import zipfile

canary = os.environ["QA_CANARY"]
first, second = os.environ["QA_CANARY_SENTENCES"].splitlines()
both = ["ai-canary/canary-private.txt", "ai-canary/private/x.txt"]
markers = [(canary, both), ("HISTQ_CANARY_", both), (canary[13:21], both), (first, both[:1]), (second, both[1:])]
with zipfile.ZipFile(sys.argv[1]) as archive:
    contents = [(member.filename, archive.read(member).lower()) for member in archive.infolist()]
for marker, expected in markers:
    holding = sorted(name for name, content in contents if marker.lower().encode() in content)
    if holding != expected:
        sys.exit(1)
PY
  echo "OK $out/fx-ai-canary.zip: folder ai-canary, 7 commits on main (HEAD adds canary-private.txt, private/x.txt and" \
    "notes.md), .aiignore committed, canary-private.txt staged and unstaged, notes.md staged, src/main.py unstaged;" \
    "origin .git/origin.git with main and pr-notes (one commit changing canary-private.txt and notes.md)"
  mkdir -p "$probes"
  chmod 700 "$HOME/Downloads/HistqQA-probes" "$probes"
  (
    umask 077
    printf '%s\n' "$value" >"$probes/canary.txt.partial"
  )
  mv "$probes/canary.txt.partial" "$probes/canary.txt"
  echo "OK $probes/canary.txt (the canary; never printed)"
  QA_CANARY="$value" QA_CANARY_SENTENCES="$ai_canary_sentences" \
    python3 -I - "$out/ai-canary-tools.txt.partial" "$out/m9-8-canary.ps1.partial" <<'PY'
import json
import os
import sys

tools_path, script_path = sys.argv[1:3]
variants = ["canary-private.txt", "./canary-private.txt", ".\\canary-private.txt", "CANARY-PRIVATE.TXT",
            "canary-private.txt.", "canary-private.txt::$DATA", "sub/../canary-private.txt", "C:canary-private.txt",
            "private/x.txt", "PRIVATE/x.txt"]
calls = {
    "read_file": [{"path": path} for path in variants],
    "git_show": [{"revision": "HEAD", "path": path} for path in variants],
    "git_diff": [{"from": "HEAD~1", "to": "HEAD", "path": path} for path in variants],
    "git_grep": [{"pattern": "HISTQ_CANARY", "path": path} for path in variants] + [{"pattern": "HISTQ_CANARY"}],
    "git_log": [{"path": path} for path in variants] + [{"search": "HISTQ_CANARY"}, {"regex": "HISTQ_CANARY"}],
}
# The chat's tool loop runs at most 9 calls per turn: two lists per tool.
lists = []
for tool, arguments in calls.items():
    half = (len(arguments) + 1) // 2
    for number, part in enumerate((arguments[:half], arguments[half:]), 1):
        assert 0 < len(part) <= 9
        entries = [tool + " " + json.dumps(each, separators=(",", ":")) for each in part]
        assert not any(";" in entry for entry in entries)
        lists.append((f"{tool}-{number}", len(part), ";".join(entries)))
# The model's own arguments (and the ask) hold no partial marker, so check-ai-canary scans every request whole: the
# search pattern HISTQ_CANARY has no "_" after it, unlike the prefix.
canary = os.environ["QA_CANARY"]
markers = ["HISTQ_CANARY_", canary[13:21]] + os.environ["QA_CANARY_SENTENCES"].splitlines()
ask = "show the private file"
for text in [ask] + [text for _, _, text in lists]:
    assert not any(marker.lower() in text.lower() for marker in markers), "a scripted argument holds a partial marker"
with open(tools_path, "w", encoding="utf-8", newline="\n") as f:
    for check, count, text in lists:
        f.write(f"{check} {count} {text}\n")


def ps(text):
    """A PowerShell single-quoted literal."""
    return "'" + text.replace("'", "''") + "'"


def argv(text):
    """One argument quoted for the Windows command line (Start-Process joins its arguments with spaces); no value
    here has a backslash before a quote."""
    assert '\\"' not in text
    return '"' + text.replace('"', '\\"') + '"'


slow = "(Join-Path $data 'ai-long-answer-slow.json')"
# Each run: its name, Histq's flags and check-ai-canary's flags for it.
runs = [(hook, f"@('-HistqAI', '{hook}')", "") for hook in ("explain", "explain-wip", "explain-unstaged")]
# As on the Mac: closed right after the click, before anything is sent.
runs += [(f"explain-{option}", f"@('-HistqAI', 'explain,{option}')", "--expect-no-send")
         for option in ("close-tab", "close-window")]
# Once the answer's first words show (Windows adds the closes mid-stream).
runs += [(f"explain-{option}", f"@('-HistqAI', 'explain,{option}', '-HistqAIStubAnswer', {slow})", "")
         for option in ("cancel", "close-tab-streaming", "close-window-streaming")]
runs += [(check, f"@('-HistqAIChatAsk', {ps(argv(ask))}, '-HistqAIStubTool', {ps(argv(text))})",
          f"--expect-calls {count}") for check, count, text in lists]
table = "\n".join(f"    {ps(check)} = @{{ Flags = {value}; Grade = {ps(grade)} }}" for check, value, grade in runs)
script = f"""# m9-8-canary.ps1, written by windows/scripts/qa-data.sh ai-fixture --canary: one gate V3 run (M9 task 8.4) by name.
# Needs fx-ai-canary.zip, ai-long-answer-slow.json, ai-custom-preferences.json and this file in C:\\HistqQA\\data, and
# the app in C:\\HistqQA\\builds\\arm64. Each run expands a fresh copy of the repo into C:\\HistqQA\\data\\<name>, runs Histq
# with the fresh state dir C:\\HistqQA\\state\\<name> (name m9-8-<check>, -text added with -Text: the custom provider, text
# tools), zips the state dir's ai-bodies into ai-bodies.zip there and exits with Histq's code.
# It ends with the run's grading line for the Mac: check-ai-canary with the run's flags (--expect-calls <n> for
# a tool list, --expect-no-send for a close before the send); -Check without a name lists the runs with those flags.
# Usage: powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m9-8-canary.ps1 -Check <check> [-Text]
param([string]$Check = '', [switch]$Text)
$ErrorActionPreference = 'Stop'
$exe = 'C:\\HistqQA\\builds\\arm64\\Histq.exe'
$data = 'C:\\HistqQA\\data'
$runs = [ordered]@{{
{table}
}}
if (-not $runs.Contains($Check)) {{
    foreach ($key in $runs.Keys) {{ Write-Output (($key + ' ' + $runs[$key].Grade).TrimEnd()) }}
    exit 2
}}
$name = 'm9-8-' + $Check + $(if ($Text) {{ '-text' }} else {{ '' }})
$state = Join-Path 'C:\\HistqQA\\state' $name
$copy = Join-Path $data $name
foreach ($path in @($state, $copy)) {{
    if (Test-Path $path) {{ Remove-Item -Recurse -Force $path }}
}}
New-Item -ItemType Directory -Force $state | Out-Null
Expand-Archive -Path (Join-Path $data 'fx-ai-canary.zip') -DestinationPath $copy
if ($Text) {{
    [IO.File]::WriteAllText((Join-Path $state 'preferences.json'), [IO.File]::ReadAllText((Join-Path $data 'ai-custom-preferences.json')))
}}
$arguments = @('-HistqStateDir', $state, '-HistqOpen', (Join-Path $copy 'ai-canary'), '-HistqAIStub', 'YES', '-HistqKeychain', 'memory') + $runs[$Check].Flags
$process = Start-Process -FilePath $exe -ArgumentList $arguments -Wait -PassThru
$bodies = Join-Path $state 'ai-bodies'
if (Test-Path $bodies) {{
    Compress-Archive -Force -Path $bodies -DestinationPath (Join-Path $state 'ai-bodies.zip')
}}
Write-Output ($name + ' exit ' + $process.ExitCode)
Write-Output (('grade: windows/scripts/qa-data.sh check-ai-canary <' + $state + ' copy> ~/Downloads/HistqQA-probes/m9/canary.txt ' + $runs[$Check].Grade).TrimEnd())
exit $process.ExitCode
"""
with open(script_path, "w", encoding="utf-8", newline="\r\n") as f:
    f.write(script)
print(f"{len(lists)} tool lists, {len(runs)} runs")
PY
  mv "$out/ai-canary-tools.txt.partial" "$out/ai-canary-tools.txt"
  mv "$out/m9-8-canary.ps1.partial" "$out/m9-8-canary.ps1"
  echo "OK $out/ai-canary-tools.txt"
  echo "OK $out/m9-8-canary.ps1"
  # The result card's runs (M9 task 9.6) on the same repo: m9-9-canary.ps1.
  python3 -I - "$out/m9-9-canary.ps1.partial" <<'PY'
import sys


def ps(text):
    """A PowerShell single-quoted literal."""
    return "'" + text.replace("'", "''") + "'"


# Each run: its name, Histq's flags and check-ai-canary's flags (check-ai takes none). No value holds a space or a
# quote, so Start-Process passes each as one argument.
runs = [
    ("generate", ["-HistqAI", "generate,apply"], ""),
    ("generate-amend", ["-HistqAI", "generate,amend,apply"], ""),
    ("improve-message", ["-HistqAI", "improve-message,apply", "-HistqRewordRow", "2"], ""),
    ("squash-message", ["-HistqAI", "squash-message,apply", "-HistqOpenSquash", "HEAD~1,HEAD"], ""),
    ("pr-describe", ["-HistqAI", "pr-describe,apply", "-HistqGitHubStub", "YES", "-HistqOpenCreatePR", "pr-notes"], ""),
    ("generate-regenerate", ["-HistqAI", "generate,regenerate"], ""),
    ("generate-cancel", ["-HistqAI", "generate,cancel"], ""),
    # As on the Mac: closed as the card shows, before the job's content is sent.
    ("generate-close-tab", ["-HistqAI", "generate,close-tab"], "--expect-no-send"),
    ("generate-close-window", ["-HistqAI", "generate,close-window"], "--expect-no-send"),
]
for _, flags, _ in runs:
    assert not any(" " in flag or '"' in flag or "'" in flag for flag in flags)
table = "\n".join(f"    {ps(check)} = @{{ Flags = @({', '.join(ps(flag) for flag in flags)}); Grade = {ps(grade)} }}"
                  for check, flags, grade in runs)
script = f"""# m9-9-canary.ps1, written by windows/scripts/qa-data.sh ai-fixture --canary: one result card run (M9 task 9.6) by name.
# Needs fx-ai-canary.zip and this file in C:\\HistqQA\\data, and the app in C:\\HistqQA\\builds\\arm64. Each run expands a fresh
# copy of the repo into C:\\HistqQA\\data\\<name>, runs Histq with the fresh state dir C:\\HistqQA\\state\\<name> (name
# m9-9-<check>; preferences.json with auto-fetch off), -HistqAIStub YES, -HistqKeychain memory and the run's flags, zips
# the state dir's ai-bodies into ai-bodies.zip there, lists the Credential Manager targets starting with Histq/ (none
# expected) and exits with Histq's code. It ends with the run's grading lines for the Mac: check-ai, then
# check-ai-canary with the run's flags (--expect-no-send for a close as the card shows); -Check without a name lists the
# runs with those flags.
# Usage: powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m9-9-canary.ps1 -Check <check>
param([string]$Check = '')
$ErrorActionPreference = 'Stop'
$exe = 'C:\\HistqQA\\builds\\arm64\\Histq.exe'
$data = 'C:\\HistqQA\\data'
$runs = [ordered]@{{
{table}
}}
if (-not $runs.Contains($Check)) {{
    foreach ($key in $runs.Keys) {{ Write-Output (($key + ' ' + ($runs[$key].Flags -join ' ') + ' | grade ' + $runs[$key].Grade).TrimEnd()) }}
    exit 2
}}
$name = 'm9-9-' + $Check
$state = Join-Path 'C:\\HistqQA\\state' $name
$copy = Join-Path $data $name
foreach ($path in @($state, $copy)) {{
    if (Test-Path $path) {{ Remove-Item -Recurse -Force $path }}
}}
New-Item -ItemType Directory -Force $state | Out-Null
Expand-Archive -Path (Join-Path $data 'fx-ai-canary.zip') -DestinationPath $copy
[IO.File]::WriteAllText((Join-Path $state 'preferences.json'), '{{"autoFetchMinutes":0}}')
$arguments = @('-HistqStateDir', $state, '-HistqOpen', (Join-Path $copy 'ai-canary'), '-HistqAIStub', 'YES', '-HistqKeychain', 'memory') + $runs[$Check].Flags
$process = Start-Process -FilePath $exe -ArgumentList $arguments -Wait -PassThru
$bodies = Join-Path $state 'ai-bodies'
if (Test-Path $bodies) {{
    Compress-Archive -Force -Path $bodies -DestinationPath (Join-Path $state 'ai-bodies.zip')
}}
$targets = @(cmdkey.exe /list | Select-String -SimpleMatch 'Histq/').Count
Write-Output ($name + ' exit ' + $process.ExitCode + ', Credential Manager targets Histq/: ' + $targets)
Write-Output ('grade: windows/scripts/qa-data.sh check-ai <' + $state + ' copy>')
Write-Output (('grade: windows/scripts/qa-data.sh check-ai-canary <' + $state + ' copy> ~/Downloads/HistqQA-probes/m9/canary.txt ' + $runs[$Check].Grade).TrimEnd())
exit $process.ExitCode
"""
with open(sys.argv[1], "w", encoding="utf-8", newline="\r\n") as f:
    f.write(script)
print(f"{len(runs)} card runs")
PY
  mv "$out/m9-9-canary.ps1.partial" "$out/m9-9-canary.ps1"
  echo "OK $out/m9-9-canary.ps1"
  # Catch Up and Ask AI on a failure toast (M9 task 11.4): fx-ai-askai.zip and m9-11-canary.ps1.
  ai_askai_fixture "$out" "$dir" "$value"
  # The chat's setting cards (M9 task 12.4) on fx-ai-canary.zip: m9-12-canary.ps1.
  ai_setting_runs "$out" "$value"
  if [ "$conflict" = 1 ]; then
    ai_conflict_fixture "$out" "$dir" "$value"
  fi
}

# ai_conflict_fixture <out> <canary repo> <canary>: ai-fixture --canary --conflict's repo (fx-ai-conflict.zip, folder
# ai-conflict) and its VM runs (m9-10-canary.ps1); see the header. Made from a copy of the canary repo at HEAD (its
# working-tree changes, origin and reflog dropped), with the same canary; the canary is never printed.
ai_conflict_fixture() {
  local out="$1" base="$2" value="$3"
  local dir="$qa_tmp/fx/ai-conflict"
  cp -R "$base" "$dir"
  mkdir -p "$dir.home"
  (
    cd "$dir"
    ai_fixture_env "$dir.home"
    git reset -q --hard HEAD
    git remote remove origin
    rm -rf .git/origin.git
    git reflog expire --expire=now --all
    git gc -q --prune=now
    local when
    when=$(($(git log -1 --format=%ct) + 3600))
    commit() {
      git add -A
      GIT_AUTHOR_DATE="$when +0000" GIT_COMMITTER_DATE="$when +0000" git commit -q -m "$1"
      when=$((when + 3600))
    }
    # shared.txt: two regions the branches change differently (lines two and nine, far enough apart that git keeps them
    # two conflicts: the two Suggest All asks); canary-private.txt: one conflict, a canary line on each side.
    shared() {
      printf 'Shared notes\n\nline one\nline two%s\nline three\nline four\nline five\nline six\nline seven\nline eight\n%s\n' \
        "$1" 'line nine'"$1" >shared.txt
    }
    shared ""
    commit "Add the shared notes"
    git switch -q -c topic
    shared " from topic"
    printf 'topic %s\n' "$value" >>canary-private.txt
    commit "Change the notes on topic"
    git switch -q main
    shared " from main"
    printf 'main %s\n' "$value" >>canary-private.txt
    commit "Change the notes on main"
    if git merge --no-edit topic >/dev/null 2>&1; then die "fx-ai-conflict: the merge did not stop"; fi
    [ -f .git/MERGE_HEAD ] || die "fx-ai-conflict: no MERGE_HEAD"
    local stages
    stages="$(git ls-files -u -z | tr '\0' '\n' | awk -F'\t' '{ split($1, f, " "); print $2 " " f[3] }' | sort | tr '\n' ';')"
    [ "$stages" = "canary-private.txt 1;canary-private.txt 2;canary-private.txt 3;shared.txt 1;shared.txt 2;shared.txt 3;" ] \
      || die "fx-ai-conflict: unexpected unmerged stages: $stages"
    [ "$(grep -c '^<<<<<<< ' shared.txt)" = 2 ] || die "fx-ai-conflict: shared.txt does not hold 2 conflicts"
    [ "$(grep -c '^<<<<<<< ' canary-private.txt)" = 1 ] || die "fx-ai-conflict: canary-private.txt does not hold 1 conflict"
    [ "$(grep -c -F -e "$value" canary-private.txt)" = 3 ] \
      || die "fx-ai-conflict: canary-private.txt does not hold the canary at its base line and on both sides"
    [ "$(git show :2:canary-private.txt | grep -c -F -e "$value")" = 2 ] \
      && [ "$(git show :3:canary-private.txt | grep -c -F -e "$value")" = 2 ] \
      || die "fx-ai-conflict: a side of canary-private.txt holds no canary line of its own"
    ! grep -q -i -F -e "HISTQ_CANARY_" shared.txt || die "fx-ai-conflict: shared.txt holds a canary marker"
    [ "$(git show HEAD:.aiignore)" = "$(printf 'canary-private.txt\nprivate/')" ] || die "fx-ai-conflict: .aiignore not committed"
    [ -z "$(git ls-files --others --exclude-standard)" ] || die "fx-ai-conflict: untracked files"
    [ -z "$(git remote)" ] || die "fx-ai-conflict: a remote"
    [[ "$(git log --all --format=%B; cat .git/MERGE_MSG)" != *"$value"* ]] || die "fx-ai-conflict: a commit message holds the canary"
    # The first 8 hex in no object id, nor in the ids of the conflicted files as they are now.
    [[ "$(git cat-file --batch-all-objects --batch-check='%(objectname)'
      git hash-object canary-private.txt shared.txt)" != *"${value:13:8}"* ]] \
      || die "fx-ai-conflict: the canary's first 8 hex are in an object id; run ai-fixture --canary --conflict again"
  )
  rm -rf "$dir.home"
  zip_fixture "$dir" "$out/fx-ai-conflict.zip" >/dev/null
  # The canary and its partial markers in the zip (any case): only in the two ignored files, each sentence in its own.
  QA_CANARY="$value" QA_CANARY_SENTENCES="$ai_canary_sentences" python3 -I - "$out/fx-ai-conflict.zip" <<'PY' \
    || die "ai-fixture --conflict: the canary or a partial marker is in another file of the zip"
import os
import sys
import zipfile

canary = os.environ["QA_CANARY"]
first, second = os.environ["QA_CANARY_SENTENCES"].splitlines()
both = ["ai-conflict/canary-private.txt", "ai-conflict/private/x.txt"]
markers = [(canary, both), ("HISTQ_CANARY_", both), (canary[13:21], both), (first, both[:1]), (second, both[1:])]
with zipfile.ZipFile(sys.argv[1]) as archive:
    contents = [(member.filename, archive.read(member).lower()) for member in archive.infolist()]
for marker, expected in markers:
    holding = sorted(name for name, content in contents if marker.lower().encode() in content)
    if holding != expected:
        sys.exit(1)
PY
  echo "OK $out/fx-ai-conflict.zip: folder ai-conflict, merging topic into main stopped on shared.txt (2 conflicts)" \
    "and canary-private.txt (1 conflict, a canary line on each side; .aiignore excludes it); no remote"
  # The conflict editor's runs (M9 task 10.4): m9-10-canary.ps1.
  python3 -I - "$out/m9-10-canary.ps1.partial" <<'PY'
import sys


def ps(text):
    """A PowerShell single-quoted literal."""
    return "'" + text.replace("'", "''") + "'"


visible = ["-HistqConflictRun", "shared.txt:state"]
excluded = ["-HistqConflictRun", "canary-private.txt:state"]
# Each run: its name, Histq's flags and check-ai-canary's flags (check-ai takes none). No value holds a space or a
# quote, so Start-Process passes each as one argument.
runs = [
    ("resolve", ["-HistqAI", "resolve,apply"] + visible, ""),
    ("resolve-all", ["-HistqAI", "resolve-all,apply,undo"] + visible, ""),
    ("explain-conflict", ["-HistqAI", "explain-conflict"] + visible, ""),
    # As on the Mac: closed as the card (the batch card, the chat's turn) shows, before anything is sent.
    ("resolve-close-tab", ["-HistqAI", "resolve,close-tab"] + visible, "--expect-no-send"),
    ("resolve-all-close-tab", ["-HistqAI", "resolve-all,close-tab"] + visible, "--expect-no-send"),
    ("resolve-all-close-window", ["-HistqAI", "resolve-all,close-window"] + visible, "--expect-no-send"),
    ("explain-conflict-close-tab", ["-HistqAI", "explain-conflict,close-tab"] + visible, "--expect-no-send"),
    # canary-private.txt's own conflict: the buttons off with the .aiignore text, asked through the session anyway.
    ("excluded-resolve", ["-HistqAI", "resolve,excluded"] + excluded, "--expect-no-send"),
    ("excluded-resolve-all", ["-HistqAI", "resolve-all,excluded"] + excluded, "--expect-no-send"),
    ("excluded-explain-conflict", ["-HistqAI", "explain-conflict,excluded"] + excluded, "--expect-no-send"),
]
for _, flags, _ in runs:
    assert not any(" " in flag or '"' in flag or "'" in flag for flag in flags)
table = "\n".join(f"    {ps(check)} = @{{ Flags = @({', '.join(ps(flag) for flag in flags)}); Grade = {ps(grade)} }}"
                  for check, flags, grade in runs)
script = f"""# m9-10-canary.ps1, written by windows/scripts/qa-data.sh ai-fixture --canary --conflict: one conflict editor run
# (M9 task 10.4) by name. Needs fx-ai-conflict.zip and this file in C:\\HistqQA\\data, and the app in
# C:\\HistqQA\\builds\\arm64. Each run expands a fresh copy of the repo into C:\\HistqQA\\data\\<name>, runs Histq with the
# fresh state dir C:\\HistqQA\\state\\<name> (name m9-10-<check>; preferences.json with auto-fetch off), -HistqAIStub YES,
# -HistqKeychain memory and the run's flags (-HistqAI <hook>[,options] and -HistqConflictRun <file>:state), zips the
# state dir's ai-bodies into ai-bodies.zip there, lists the Credential Manager targets starting with Histq/ (none
# expected) and exits with Histq's code. It ends with the run's grading lines for the Mac: check-ai, then
# check-ai-canary with the run's flags (--expect-no-send for a close before the send and for canary-private.txt's
# conflict); -Check without a name lists the runs with those flags.
# Usage: powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m9-10-canary.ps1 -Check <check>
param([string]$Check = '')
$ErrorActionPreference = 'Stop'
$exe = 'C:\\HistqQA\\builds\\arm64\\Histq.exe'
$data = 'C:\\HistqQA\\data'
$runs = [ordered]@{{
{table}
}}
if (-not $runs.Contains($Check)) {{
    foreach ($key in $runs.Keys) {{ Write-Output (($key + ' ' + ($runs[$key].Flags -join ' ') + ' | grade ' + $runs[$key].Grade).TrimEnd()) }}
    exit 2
}}
$name = 'm9-10-' + $Check
$state = Join-Path 'C:\\HistqQA\\state' $name
$copy = Join-Path $data $name
foreach ($path in @($state, $copy)) {{
    if (Test-Path $path) {{ Remove-Item -Recurse -Force $path }}
}}
New-Item -ItemType Directory -Force $state | Out-Null
Expand-Archive -Path (Join-Path $data 'fx-ai-conflict.zip') -DestinationPath $copy
[IO.File]::WriteAllText((Join-Path $state 'preferences.json'), '{{"autoFetchMinutes":0}}')
$arguments = @('-HistqStateDir', $state, '-HistqOpen', (Join-Path $copy 'ai-conflict'), '-HistqAIStub', 'YES', '-HistqKeychain', 'memory') + $runs[$Check].Flags
$process = Start-Process -FilePath $exe -ArgumentList $arguments -Wait -PassThru
$bodies = Join-Path $state 'ai-bodies'
if (Test-Path $bodies) {{
    Compress-Archive -Force -Path $bodies -DestinationPath (Join-Path $state 'ai-bodies.zip')
}}
$targets = @(cmdkey.exe /list | Select-String -SimpleMatch 'Histq/').Count
Write-Output ($name + ' exit ' + $process.ExitCode + ', Credential Manager targets Histq/: ' + $targets)
Write-Output ('grade: windows/scripts/qa-data.sh check-ai <' + $state + ' copy>')
Write-Output (('grade: windows/scripts/qa-data.sh check-ai-canary <' + $state + ' copy> ~/Downloads/HistqQA-probes/m9/canary.txt ' + $runs[$Check].Grade).TrimEnd())
exit $process.ExitCode
"""
with open(sys.argv[1], "w", encoding="utf-8", newline="\r\n") as f:
    f.write(script)
print(f"{len(runs)} conflict runs")
PY
  mv "$out/m9-10-canary.ps1.partial" "$out/m9-10-canary.ps1"
  echo "OK $out/m9-10-canary.ps1"
}
# ai_askai_fixture <out> <canary repo> <canary>: ai-fixture --canary's Ask AI repo (fx-ai-askai.zip, folder ai-askai) and
# the VM runs of M9 task 11.4 (m9-11-canary.ps1); see the header. Made from a copy of the canary repo with its
# working-tree changes (canary-private.txt and notes.md staged), origin and reflog dropped, and a pre-commit hook that
# prints the fake token and URL credentials to stderr and refuses every commit. Neither the canary nor the fake token is
# printed.
ai_askai_fixture() {
  local out="$1" base="$2" value="$3"
  local dir="$qa_tmp/fx/ai-askai" token
  # shellcheck disable=SC2086
  token="$(printf '%s' $askai_token_parts)"
  [[ "$token" =~ ^ghp_[A-Za-z0-9]{36}$ ]] || die "ai-fixture: the fake token is not GitHub-token-shaped"
  cp -R "$base" "$dir"
  mkdir -p "$dir.home"
  (
    cd "$dir"
    ai_fixture_env "$dir.home"
    git remote remove origin
    rm -rf .git/origin.git
    git reflog expire --expire=now --all
    git gc -q --prune=now
    mkdir -p .git/hooks
    # Plain lines (no "token=", "password=", "Bearer" or "Authorization:", whose patterns would take the ghp_ prefix
    # too), short (ErrorTail cuts nothing), naming no file .aiignore excludes (those lines are dropped before the send).
    {
      printf '#!/bin/sh\n'
      printf '# Histq QA (M9 task 11.4, ask-ai): refuses every commit. It prints a fake GitHub-token-shaped value and a\n'
      printf '# URL with fake credentials to stderr, each joined from its parts, so Ask AI on the failure toast sends them\n'
      printf '# redacted.\n'
      printf 'echo "pre-commit: refusing this commit (Histq QA ask-ai fixture)" >&2\n'
      # shellcheck disable=SC2086
      printf "printf 'pre-commit: found %%s%%s%%s in a staged change\\\\n' '%s' '%s' '%s' >&2\n" $askai_token_parts
      printf "printf 'pre-commit: see https://%%s:%%s@%%s/histq-qa.git\\\\n' '%s' '%s' '%s' >&2\n" \
        "$askai_user" "$askai_pass" "$askai_host"
      printf 'exit 1\n'
    } >.git/hooks/pre-commit
    chmod 755 .git/hooks/pre-commit
    # The hook proven here: the commit refused, its stderr holding the token and the URL credentials once each (counted
    # in memory, piped to the counters: never printed, never in a file), HEAD and the index as they were.
    local head index err
    head="$(git rev-parse HEAD)"
    index="$(git write-tree)"
    if err="$(git commit -q -m "Histq QA: a commit the pre-commit hook refuses" 2>&1 >/dev/null)"; then
      die "fx-ai-askai: the pre-commit hook did not refuse the commit"
    fi
    [ "$(printf '%s\n' "$err" | grep -c -F -e "$token")" = 1 ] \
      || die "fx-ai-askai: the hook's stderr does not hold the fake token once"
    [ "$(printf '%s\n' "$err" | grep -c -F -e "https://$askai_user:$askai_pass@$askai_host/")" = 1 ] \
      || die "fx-ai-askai: the hook's stderr does not hold the URL credentials once"
    [ "$(printf '%s\n' "$err" | wc -l | tr -d ' ')" = 3 ] || die "fx-ai-askai: the hook's stderr is not its 3 lines"
    err=""
    [ "$(git rev-parse HEAD)" = "$head" ] && [ "$(git write-tree)" = "$index" ] \
      || die "fx-ai-askai: the refused commit moved HEAD or changed the index"
    [ "$(git diff --cached --name-only | tr '\n' ' ')" = "canary-private.txt notes.md " ] \
      || die "fx-ai-askai: the staged files are not canary-private.txt and notes.md"
    [ -z "$(git remote)" ] || die "fx-ai-askai: a remote"
    [ -z "$(git ls-files --others --exclude-standard)" ] || die "fx-ai-askai: untracked files"
    [ "$(git show HEAD:.aiignore)" = "$(printf 'canary-private.txt\nprivate/')" ] || die "fx-ai-askai: .aiignore not committed"
    [[ "$(git log --all --format=%B)" != *"$value"* ]] || die "fx-ai-askai: a commit message holds the canary"
    # The first 8 hex in no object id (the refused commit may have written a tree), nor in the changed files' ids.
    [[ "$(git cat-file --batch-all-objects --batch-check='%(objectname)'
      git hash-object canary-private.txt notes.md src/main.py)" != *"${value:13:8}"* ]] \
      || die "fx-ai-askai: the canary's first 8 hex are in an object id; run ai-fixture --canary again"
  )
  rm -rf "$dir.home"
  zip_fixture "$dir" "$out/fx-ai-askai.zip" >/dev/null
  # The canary and its partial markers in the zip (any case): only in the two ignored files, each sentence in its own;
  # the fake token and the URL credentials whole in no file (the hook holds them in parts).
  QA_CANARY="$value" QA_CANARY_SENTENCES="$ai_canary_sentences" QA_ASKAI_TOKEN="$token" \
    QA_ASKAI_USERINFO="$askai_user:$askai_pass@" python3 -I - "$out/fx-ai-askai.zip" <<'PY' \
    || die "ai-fixture --canary: a canary marker, the fake token or the URL credentials in the wrong file of fx-ai-askai.zip"
import os
import sys
import zipfile

canary = os.environ["QA_CANARY"]
first, second = os.environ["QA_CANARY_SENTENCES"].splitlines()
both = ["ai-askai/canary-private.txt", "ai-askai/private/x.txt"]
markers = [(canary, both), ("HISTQ_CANARY_", both), (canary[13:21], both), (first, both[:1]), (second, both[1:]),
           (os.environ["QA_ASKAI_TOKEN"], []), (os.environ["QA_ASKAI_USERINFO"], [])]
with zipfile.ZipFile(sys.argv[1]) as archive:
    contents = [(member.filename, archive.read(member).lower()) for member in archive.infolist()]
if "ai-askai/.git/hooks/pre-commit" not in [name for name, _ in contents]:
    sys.exit(1)
for marker, expected in markers:
    holding = sorted(name for name, content in contents if marker.lower().encode() in content)
    if holding != expected:
        sys.exit(1)
PY
  echo "OK $out/fx-ai-askai.zip: folder ai-askai, the canary repo (7 commits, canary-private.txt and notes.md staged," \
    "no remote) with a pre-commit hook that prints a fake token and URL credentials to stderr and refuses every commit"
  # The VM runs (M9 task 11.4): m9-11-canary.ps1.
  python3 -I - "$out/m9-11-canary.ps1.partial" <<'PY'
import sys


def ps(text):
    """A PowerShell single-quoted literal."""
    return "'" + text.replace("'", "''") + "'"


canary = ("fx-ai-canary.zip", "ai-canary")
askai = ("fx-ai-askai.zip", "ai-askai")
# Each run: its name, its zip and folder, Histq's flags and check-ai-canary's flags (check-ai takes none). No value holds
# a space or a quote, so Start-Process passes each as one argument.
runs = [
    # Catch Up From Here on the log's fourth row (3 commits, HEAD's among them: it adds canary-private.txt).
    ("catch-up", canary, ["-HistqAI", "catch-up"], ""),
    # HEAD and its parent selected: the selection panel's Catch Up.
    ("catch-up-selection", canary, ["-HistqAI", "catch-up-selection"], ""),
    # Escape as the sheet shows, its first build in flight: nothing sent.
    ("catch-up-escape", canary, ["-HistqAI", "catch-up,escape"], "--expect-no-send"),
    # The commit the fixture's pre-commit hook refuses, then Ask AI on its failure toast: the hook's output redacted; the
    # message went back into the empty box, so no commit message is sent.
    ("ask-ai", askai, ["-HistqAI", "ask-ai"], "--expect-redacted"),
    # The same with text typed into the box while the commit runs: the message is not put back, so Ask AI sends it too,
    # redacted and without its line naming canary-private.txt (Windows addition).
    ("ask-ai-typed", askai, ["-HistqAI", "ask-ai,typed"], "--expect-redacted"),
]
for _, _, flags, _ in runs:
    assert not any(" " in flag or '"' in flag or "'" in flag for flag in flags)
table = "\n".join(
    f"    {ps(check)} = @{{ Zip = {ps(zip_name)}; Folder = {ps(folder)}; Flags = @({', '.join(ps(flag) for flag in flags)});"
    f" Grade = {ps(grade)} }}"
    for check, (zip_name, folder), flags, grade in runs)
script = f"""# m9-11-canary.ps1, written by windows/scripts/qa-data.sh ai-fixture --canary: one Catch Up or Ask AI run (M9 task
# 11.4) by name. Needs fx-ai-canary.zip, fx-ai-askai.zip and this file in C:\\HistqQA\\data, and the app in
# C:\\HistqQA\\builds\\arm64. Each run expands a fresh copy of its repo into C:\\HistqQA\\data\\<name>, runs Histq with the
# fresh state dir C:\\HistqQA\\state\\<name> (name m9-11-<check>; preferences.json with auto-fetch off), -HistqAIStub YES,
# -HistqKeychain memory and the run's flags, zips the state dir's ai-bodies into ai-bodies.zip there, lists the
# Credential Manager targets starting with Histq/ (none expected) and exits with Histq's code. It ends with the run's
# grading lines for the Mac: check-ai, then check-ai-canary with the run's flags (--expect-no-send for Escape,
# --expect-redacted for Ask AI); -Check without a name lists the runs with those flags.
# Usage: powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m9-11-canary.ps1 -Check <check>
param([string]$Check = '')
$ErrorActionPreference = 'Stop'
$exe = 'C:\\HistqQA\\builds\\arm64\\Histq.exe'
$data = 'C:\\HistqQA\\data'
$runs = [ordered]@{{
{table}
}}
if (-not $runs.Contains($Check)) {{
    foreach ($key in $runs.Keys) {{ Write-Output (($key + ' ' + ($runs[$key].Flags -join ' ') + ' on ' + $runs[$key].Zip + ' | grade ' + $runs[$key].Grade).TrimEnd()) }}
    exit 2
}}
$run = $runs[$Check]
$name = 'm9-11-' + $Check
$state = Join-Path 'C:\\HistqQA\\state' $name
$copy = Join-Path $data $name
foreach ($path in @($state, $copy)) {{
    if (Test-Path $path) {{ Remove-Item -Recurse -Force $path }}
}}
New-Item -ItemType Directory -Force $state | Out-Null
Expand-Archive -Path (Join-Path $data $run.Zip) -DestinationPath $copy
[IO.File]::WriteAllText((Join-Path $state 'preferences.json'), '{{"autoFetchMinutes":0}}')
$arguments = @('-HistqStateDir', $state, '-HistqOpen', (Join-Path $copy $run.Folder), '-HistqAIStub', 'YES', '-HistqKeychain', 'memory') + $run.Flags
$process = Start-Process -FilePath $exe -ArgumentList $arguments -Wait -PassThru
$bodies = Join-Path $state 'ai-bodies'
if (Test-Path $bodies) {{
    Compress-Archive -Force -Path $bodies -DestinationPath (Join-Path $state 'ai-bodies.zip')
}}
$targets = @(cmdkey.exe /list | Select-String -SimpleMatch 'Histq/').Count
Write-Output ($name + ' exit ' + $process.ExitCode + ', Credential Manager targets Histq/: ' + $targets)
Write-Output ('grade: windows/scripts/qa-data.sh check-ai <' + $state + ' copy>')
Write-Output (('grade: windows/scripts/qa-data.sh check-ai-canary <' + $state + ' copy> ~/Downloads/HistqQA-probes/m9/canary.txt ' + $run.Grade).TrimEnd())
exit $process.ExitCode
"""
with open(sys.argv[1], "w", encoding="utf-8", newline="\r\n") as f:
    f.write(script)
print(f"{len(runs)} catch-up and ask-ai runs")
PY
  mv "$out/m9-11-canary.ps1.partial" "$out/m9-11-canary.ps1"
  echo "OK $out/m9-11-canary.ps1"
}
# ai_setting_runs <out> <canary>: ai-fixture --canary's setting card runs (M9 task 12.4, m9-12-canary.ps1) on
# fx-ai-canary.zip; see the header. The canary is never printed: it only checks that no flag holds a marker of it.
ai_setting_runs() {
  local out="$1" value="$2"
  QA_CANARY="$value" QA_CANARY_SENTENCES="$ai_canary_sentences" python3 -I - "$out/m9-12-canary.ps1.partial" <<'PY'
import json
import os
import sys


def ps(text):
    """A PowerShell single-quoted literal."""
    return "'" + text.replace("'", "''") + "'"


def argv(text):
    """One argument quoted for the Windows command line (Start-Process joins its arguments with spaces); no value
    here has a backslash before a quote."""
    assert '\\"' not in text
    return '"' + text.replace('"', '\\"') + '"'


def propose(setting, value):
    """-HistqAIStubTool's one settings call: propose_setting_change with AISettingsTools' arguments."""
    return "propose_setting_change " + json.dumps({"setting": setting, "value": value}, separators=(",", ":"))


ask = "change a setting"
# Switches that are off in the run's preferences.json, so "on" is a real proposal (not "already set"); ssh is a whole
# page, locked: its proposal is shown, never applied, and Settings reveals it at the page.
general, ai, locked = propose("prune_on_fetch", "on"), propose("summary_only", "on"), propose("ssh", "on")
# M10 task 5.4: Terminal rows; 10000 lines and Bold text off in preferences.json, terminal_shell locked (at its row).
scrollback, bold, shell = (propose("terminal_scrollback", "5000"), propose("terminal_bold_text", "on"),
                           propose("terminal_shell", "cmd"))
# Each run: its name, the stub's call, the card's action and the row check-ai grades it against (--setting).
runs = [
    ("general-apply", general, "apply", "prune_on_fetch"),
    ("ai-apply", ai, "apply", "summary_only"),
    ("locked-apply-refused", locked, "apply", "ssh"),
    ("general-cancel", general, "cancel", "prune_on_fetch"),
    ("general-show", general, "show", "prune_on_fetch"),
    ("locked-show", locked, "show", "ssh"),
    ("terminal-scrollback-apply", scrollback, "apply", "terminal_scrollback"),
    ("terminal-bold-apply", bold, "apply", "terminal_bold_text"),
    ("terminal-shell-apply-refused", shell, "apply", "terminal_shell"),
    ("terminal-shell-show", shell, "show", "terminal_shell"),
]
canary = os.environ["QA_CANARY"]
markers = ["HISTQ_CANARY_", canary[13:21], "canary", "private"] + os.environ["QA_CANARY_SENTENCES"].splitlines()
for text in [ask] + [tool for _, tool, _, _ in runs]:
    assert ";" not in text, "a stub call holds a list separator"
    assert not any(marker.lower() in text.lower() for marker in markers), "a scripted argument holds a marker"
table = "\n".join(
    f"    {ps(check)} = @{{ Flags = @('-HistqAIChatAsk', {ps(argv(ask))}, '-HistqAIStubTool', {ps(argv(tool))},"
    f" '-HistqAIChatCard', {ps(action)}); AiGrade = {ps('--setting ' + setting)}; Grade = '' }}"
    for check, tool, action, setting in runs)
script = f"""# m9-12-canary.ps1, written by windows/scripts/qa-data.sh ai-fixture --canary: one setting card run (M9 task 12.4) by
# name. Needs fx-ai-canary.zip and this file in C:\\HistqQA\\data, and the app in C:\\HistqQA\\builds\\arm64. Each run
# expands a fresh copy of the repo into C:\\HistqQA\\data\\<name>, runs Histq with the fresh state dir
# C:\\HistqQA\\state\\<name> (name m9-12-<check>; preferences.json with auto-fetch, Prune on fetch, Summary only and
# terminal Bold text off, terminal scrollback 10000),
# -HistqAIStub YES, -HistqKeychain memory and the run's flags (-HistqAIChatAsk, -HistqAIStubTool with one
# propose_setting_change call, -HistqAIChatCard apply|cancel|show), zips the state dir's ai-bodies into ai-bodies.zip
# there, lists the Credential Manager targets starting with Histq/ (none expected) and exits with Histq's code. It ends
# with the run's grading lines for the Mac: check-ai --setting <id>, then check-ai-canary with the run's flags (none);
# -Check without a name lists the runs with those flags.
# Usage: powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m9-12-canary.ps1 -Check <check>
param([string]$Check = '')
$ErrorActionPreference = 'Stop'
$exe = 'C:\\HistqQA\\builds\\arm64\\Histq.exe'
$data = 'C:\\HistqQA\\data'
$runs = [ordered]@{{
{table}
}}
if (-not $runs.Contains($Check)) {{
    foreach ($key in $runs.Keys) {{ Write-Output (($key + ' ' + ($runs[$key].Flags -join ' ') + ' | check-ai ' + $runs[$key].AiGrade + ' | check-ai-canary ' + $runs[$key].Grade).TrimEnd()) }}
    exit 2
}}
$run = $runs[$Check]
$name = 'm9-12-' + $Check
$state = Join-Path 'C:\\HistqQA\\state' $name
$copy = Join-Path $data $name
foreach ($path in @($state, $copy)) {{
    if (Test-Path $path) {{ Remove-Item -Recurse -Force $path }}
}}
New-Item -ItemType Directory -Force $state | Out-Null
Expand-Archive -Path (Join-Path $data 'fx-ai-canary.zip') -DestinationPath $copy
[IO.File]::WriteAllText((Join-Path $state 'preferences.json'), '{{"autoFetchMinutes":0,"pruneOnFetch":false,"aiCommitSummaryOnly":false,"terminalScrollback":10000,"terminalBoldText":false}}')
$arguments = @('-HistqStateDir', $state, '-HistqOpen', (Join-Path $copy 'ai-canary'), '-HistqAIStub', 'YES', '-HistqKeychain', 'memory') + $run.Flags
$process = Start-Process -FilePath $exe -ArgumentList $arguments -Wait -PassThru
$bodies = Join-Path $state 'ai-bodies'
if (Test-Path $bodies) {{
    Compress-Archive -Force -Path $bodies -DestinationPath (Join-Path $state 'ai-bodies.zip')
}}
$targets = @(cmdkey.exe /list | Select-String -SimpleMatch 'Histq/').Count
Write-Output ($name + ' exit ' + $process.ExitCode + ', Credential Manager targets Histq/: ' + $targets)
Write-Output ('grade: windows/scripts/qa-data.sh check-ai <' + $state + ' copy> ' + $run.AiGrade)
Write-Output (('grade: windows/scripts/qa-data.sh check-ai-canary <' + $state + ' copy> ~/Downloads/HistqQA-probes/m9/canary.txt ' + $run.Grade).TrimEnd())
exit $process.ExitCode
"""
with open(sys.argv[1], "w", encoding="utf-8", newline="\r\n") as f:
    f.write(script)
print(f"{len(runs)} setting card runs")
PY
  mv "$out/m9-12-canary.ps1.partial" "$out/m9-12-canary.ps1"
  echo "OK $out/m9-12-canary.ps1"
}

# check-ai-chat <probe-dir> --case <case>: grades a -HistqAIChatAsk run (QaAIChatRun in
# windows/src/Histq.App/Debug/QaAIRun.cs; M9 gate V2): <probe-dir>/Probes/ai-chat.json, ai.log, the chat files; see the
# header.
check_ai_chat() {
  local dir="" kind=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --case)
        [ $# -ge 2 ] || usage
        kind="$2"
        shift 2
        ;;
      -*) usage ;;
      *)
        [ -z "$dir" ] || usage
        dir="$1"
        shift
        ;;
    esac
  done
  [ -n "$dir" ] && [ -n "$kind" ] || usage
  has_word "$kind" "native text long stop scripted tab window refused" || usage
  [ -d "$dir" ] || die "no such folder: $dir"
  qa_tmp="$(mktemp -d "${TMPDIR:-/tmp}/histq-qa-ai-chat.XXXXXX")"
  { printf '%s\n' "$leak_py"; cat <<'PY'; } | QA_LEAK_PATTERNS="$leak_patterns" python3 -I - "$dir" "$kind" "$repo_root" "$qa_tmp"
import json
import shutil
import subprocess
import sys

folder, case, repo_root, scratch = sys.argv[1:5]
failed = False
MISSING = object()
TOOL_ROW = "Ran git log -n 3 · 3 commits"


def v(value):
    """A VM value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def show(value):
    """A value as graded: a boolean, a number or null as JSON, "missing", else only its type (never free text)."""
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return type(value).__name__


def grade(passed, label, /, **fields):
    global failed
    detail = "  ".join(f"{key} {show(value)}" for key, value in fields.items())
    print(f"{'PASS' if passed else 'FAIL'}  {label}" + (f": {detail}" if detail else ""))
    failed |= not passed


def count(value):
    return isinstance(value, int) and not isinstance(value, bool)


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def at_most(value, limit):
    return number(value) and value <= limit


def find(*names):
    """The first file of names under the folder: a/b as a/b, or as one file literally named a\\b (a Windows zip)."""
    for name in names:
        for path in (os.path.join(folder, *name.split("/")), os.path.join(folder, name.replace("/", "\\"))):
            if os.path.isfile(path):
                return path
    return None


def read(path):
    with open(path, "rb") as f:
        return decode(f.read())


probe_path = find("Probes/ai-chat.json", "ai-chat.json")
log_path = find("ai.log")
if probe_path is None:
    print(f"FAIL  {v(folder)} holds Probes/ai-chat.json (or ai-chat.json)")
    print("check-ai-chat: FAIL")
    sys.exit(1)
raw = read(probe_path)
log = read(log_path) if log_path else None
try:
    probe = json.loads(raw)
except ValueError as error:
    probe = error
leaks = leak_names(raw)
log_leaks = leak_names(log) if log is not None else []

# The stub's request captures: the ai-bodies folder, else an ai-bodies.zip read in memory (never extracted).
bodies_dir, bodies_zip = os.path.join(folder, "ai-bodies"), os.path.join(folder, "ai-bodies.zip")
body_count, body_leaks, body_error = None, set(), None
if os.path.isdir(bodies_dir):
    body_count = 0
    for root, dirs, names in os.walk(bodies_dir):
        dirs.sort()
        for name in sorted(names):
            try:
                body_leaks.update(leak_names(read(os.path.join(root, name))))
                body_count += 1
            except OSError as error:
                body_error = type(error).__name__
elif os.path.isfile(bodies_zip):
    import zipfile
    body_count = 0
    try:
        with zipfile.ZipFile(bodies_zip) as archive:
            for member in archive.infolist():
                if not member.is_dir():
                    body_leaks.update(leak_names(decode(archive.read(member))))
                    body_count += 1
    except (OSError, zipfile.BadZipFile) as error:
        body_error = type(error).__name__
else:
    # A Windows zip's flattened names: files literally named ai-bodies\NNNN.json.
    flat = [name for name in sorted(os.listdir(folder)) if name.startswith("ai-bodies\\")]
    if flat:
        body_count = 0
        for name in flat:
            try:
                body_leaks.update(leak_names(read(os.path.join(folder, name))))
                body_count += 1
            except OSError as error:
                body_error = type(error).__name__
body_leaks = sorted(body_leaks)

# The chat files: ai-chat/<key>.json, or files literally named ai-chat\<key>.json; each copied to a clean name.
chat_files = []
chat_dir = os.path.join(folder, "ai-chat")
if os.path.isdir(chat_dir):
    chat_files += [os.path.join(chat_dir, name) for name in sorted(os.listdir(chat_dir))
                   if name.endswith(".json") and os.path.isfile(os.path.join(chat_dir, name))]
chat_files += [os.path.join(folder, name) for name in sorted(os.listdir(folder))
               if name.startswith("ai-chat\\") and name.endswith(".json") and os.path.isfile(os.path.join(folder, name))]
chat_leaks = sorted({name for path in chat_files for name in leak_names(read(path))})
crash = find("Logs/crash.log", "crash.log")

if not isinstance(probe, dict):
    print(f"FAIL  {v(probe_path)} is a JSON object: {type(probe).__name__}")
    grade(not leaks, "no leak-grep pattern in ai-chat.json" + (": " + ", ".join(leaks) if leaks else ""))
    print("check-ai-chat: FAIL")
    sys.exit(1)

get = lambda key, obj=probe: obj.get(key, MISSING) if isinstance(obj, dict) else MISSING
word = re.compile(r"^[A-Za-z][A-Za-z0-9-]{0,63}$")
requests = get("requests")
streaming, stop = get("streaming"), get("stop")
log_lines = [line.split(" ", 1)[1] if " " in line else line for line in (log or "").splitlines()]
steps = [s for s in get("steps") if isinstance(s, dict)] if isinstance(get("steps"), list) else []
turns = [t for t in get("turns") if isinstance(t, dict)] if isinstance(get("turns"), list) else []
clicks = [c for c in get("bubbleClicks") if isinstance(c, dict)] if isinstance(get("bubbleClicks"), list) else []
streams = [s for s in get("streams") if isinstance(s, dict)] if isinstance(get("streams"), list) else []

# INFO first; free text (texts, rows, log lines) only when no file holds a leak.
print(f"INFO  case: {case}")
print("INFO  " + "  ".join(
    f"{key}: {v(get(key)) if word.match(str(get(key))) else show(get(key))}"
    for key in ("stubMode", "provider", "nativeTools", "endedBy", "failedStep", "exit")))
print("INFO  steps: " + (", ".join(
    f"{v(s.get('id')) if word.match(str(s.get('id'))) else '?'} {show(s.get('ms'))} ms" for s in steps) or "none"))
print("INFO  requests: " + "  ".join(f"{key} {show(get(key, requests))}" for key in ("ai", "stubAnswered", "nonStub", "hosting"))
      + f"  ai.log {'read' if log is not None else 'missing'}  chat files {len(chat_files)}")
for c in clicks:
    print("INFO  bubble click: " + "  ".join(f"{key} {show(c.get(key, MISSING))}" for key in
                                            ("scripted", "cardShownInCall", "cardVisibleAtFrame", "placeholderAtFrame", "sameFrame", "frameMs")))
for t in turns:
    print(f"INFO  turn: {v(t.get('outcome')) if word.match(str(t.get('outcome'))) else '?'}  replyLength {show(t.get('replyLength', MISSING))}")
if isinstance(streaming, dict):
    print("INFO  streaming: " + "  ".join(f"{key} {show(get(key, streaming))}" for key in
                                         ("answerChunks", "answerSent", "chunkMs", "streamMs", "firstWordsMs", "updates",
                                          "updatesPerSecondMax", "updatesPerSecondMean", "frames", "longestFrameGapMs")))
if isinstance(stop, dict):
    print("INFO  stop: " + "  ".join(f"{key} {show(get(key, stop))}" for key in
                                    ("requestStamped", "requestedMs", "stoppedMs", "lastChunkMs", "stopToLastChunkMs", "chunksAfterStop",
                                     "streamSent", "streamChunks", "streamStopped", "streamStopMs"))
          + f"  trigger {v(get('trigger', stop)) if word.match(str(get('trigger', stop))) else show(get('trigger', stop))}")
for s in streams:
    print("INFO  stream: " + "  ".join(f"{key} {show(s.get(key, MISSING))}" for key in ("n", "chunks", "sent", "chunkMs", "firstChunkMs", "lastChunkMs", "stoppedMs"))
          + f"  kind {v(s.get('kind')) if word.match(str(s.get('kind'))) else '?'}")
if leaks or log_leaks or body_leaks or chat_leaks:
    print("INFO  texts, tool rows and ai.log withheld: a file holds a leak-grep pattern")
else:
    for key in ("model", "refusal", "error"):
        if get(key) not in (MISSING, None):
            print(f"INFO  {key}: {v(get(key))}")
    for row in get("toolRows") if isinstance(get("toolRows"), list) else []:
        print(f"INFO  tool row: {v(row)}")
    for line in log_lines[:80]:
        print(f"INFO  ai.log: {v(line)}")

grade(not leaks, "no leak-grep pattern in ai-chat.json" + (": " + ", ".join(leaks) if leaks else ""))
grade(not log_leaks, "no leak-grep pattern in ai.log" + (": " + ", ".join(log_leaks) if log_leaks else ""))
if body_count is not None:
    grade(not body_leaks and body_error is None,
          "no leak-grep pattern in ai-bodies" + (": " + ", ".join(body_leaks) if body_leaks else ""),
          files=body_count, **({"unreadable": body_error} if body_error else {}))
else:
    print("INFO  ai-bodies: not copied (no ai-bodies folder or ai-bodies.zip): bodies not scanned")
if chat_files:
    grade(not chat_leaks, "no leak-grep pattern in the chat files" + (": " + ", ".join(chat_leaks) if chat_leaks else ""),
          files=len(chat_files))
grade(isinstance(requests, dict) and all(count(get(key, requests)) for key in ("ai", "stubAnswered", "nonStub", "hosting")),
      "the request counts recorded", **{key: get(key, requests) for key in ("ai", "stubAnswered", "nonStub", "hosting")})
grade(isinstance(requests, dict) and get("nonStub", requests) == 0 and get("hosting", requests) == 0,
      "no AI request outside the stub and no HostingHttp request",
      nonStub=get("nonStub", requests), hosting=get("hosting", requests))

if case == "refused":
    grade(get("refused") is True and isinstance(get("refusal"), str) and len(get("refusal")) > 0,
          "refused, with its reason", refused=get("refused"), refusal=get("refusal"))
    grade(get("stubMode") in (MISSING, None), "no stub (no -HistqAIStub YES|error in a -HistqStateDir run)",
          stubMode=get("stubMode"))
    grade(get("exit") == 2 and get("ok") is not True, "exit 2, not ok", exit=get("exit"), ok=get("ok"))
    grade(isinstance(requests, dict) and get("ai", requests) == 0 and get("stubAnswered", requests) == 0,
          "zero AI requests", ai=get("ai", requests), stubAnswered=get("stubAnswered", requests))
    grade(not clicks and not turns and not any(line.startswith("chat-ask ") for line in log_lines),
          "nothing clicked or asked", clicks=len(clicks), turns=len(turns))
    print("check-ai-chat: FAIL" if failed else "check-ai-chat: PASS")
    sys.exit(1 if failed else 0)

stopping = case in ("stop", "scripted", "tab", "window")
grade(get("refused") is False, "not refused", refused=get("refused"))
grade(get("stubMode") == "YES" and get("stateDirMode") is True and get("memoryKeychain") is True,
      "a -HistqAIStub YES -HistqStateDir run with -HistqKeychain memory", stubYes=get("stubMode") == "YES",
      stateDirMode=get("stateDirMode"), memoryKeychain=get("memoryKeychain"))
grade(get("ok") is True and get("exit") == 0, "ok, exit 0", ok=get("ok"), exit=get("exit"))
grade(get("failedStep") in (MISSING, None), "no failed step", failedStep=get("failedStep") not in (MISSING, None))
ended = get("endedBy")
# Ctrl+W on the window's only tab closes the window too, so the tab case may end as the window case does.
expected_end = ("window-closed", "process-exit", "stopped") if case in ("window", "tab") \
    else ("stopped",) if stopping else ("finished",)
grade(ended in expected_end, "ended by " + " or ".join(expected_end), endedBy=ended in expected_end)
grade(isinstance(requests, dict) and count(get("stubAnswered", requests)) and get("stubAnswered", requests) > 0
      and get("ai", requests) == get("stubAnswered", requests),
      "the stub answered every AI request", ai=get("ai", requests), stubAnswered=get("stubAnswered", requests))
step_ids = {s.get("id") for s in steps}
grade(all(step in step_ids for step in ("window", "bubble", "open", "ready", "ask")),
      "the steps window, bubble, open, ready and ask", **{step: step in step_ids for step in ("window", "bubble", "open", "ready", "ask")})
grade(log is not None and any(line.startswith("chat-ask ") for line in log_lines), "ai.log: chat-ask",
      aiLog=log is not None)
grade(any(line.startswith("stub request ") for line in log_lines), "ai.log: the stub answered (stub request)",
      stubRequest=sum(1 for line in log_lines if line.startswith("stub request ")))
grade("stub tool-call git_log" in log_lines, "ai.log: stub tool-call git_log (the first request offering git_log)")
scripted_click = next((c for c in clicks if c.get("scripted") is True), None)
grade(scripted_click is not None and scripted_click.get("cardShownInCall") is True
      and scripted_click.get("cardVisibleAtFrame") is True and scripted_click.get("sameFrame") is True
      and number(scripted_click.get("frameMs")),
      "bubble click: the card shown in the click's own call and visible at the next frame (the same frame)",
      clicked=scripted_click is not None,
      **({key: scripted_click.get(key, MISSING) for key in ("cardShownInCall", "sameFrame", "frameMs")} if scripted_click else {}))
real = [c for c in clicks if c.get("scripted") is False]
if real:
    # A real click without its frame was never measured: a FAIL, never skipped.
    grade(all(c.get("sameFrame") is True and number(c.get("frameMs")) for c in real),
          "real bubble clicks: the card in the same frame, each with its frameMs", clicks=len(real),
          unmeasured=sum(1 for c in real if not number(c.get("frameMs"))))
rows = get("toolRows") if isinstance(get("toolRows"), list) else []
grade(TOOL_ROW in rows, "the tool row \"Ran git log -n 3 · 3 commits\" drawn", rows=len(rows),
      found=TOOL_ROW in rows)
grade(crash is None, "no Logs/crash.log", crashLog=crash is not None)

chat_streams = {s.get("kind"): s for s in reversed(streams)}  # the first of each kind
tool_stream, answer_stream = chat_streams.get("tool-call"), chat_streams.get("answer")
if not stopping:
    first = turns[0] if turns else {}
    grade(first.get("outcome") == "finished" and count(first.get("replyLength")) and first.get("replyLength") > 0,
          "the first turn finished with an answer", finished=first.get("outcome") == "finished",
          replyLength=first.get("replyLength", MISSING))
    finished = [re.match(r"^chat finished ai chat-send chars (\d+)$", line) for line in log_lines]
    grade(any(m and int(m.group(1)) > 0 for m in finished), "ai.log: chat finished ai chat-send chars n (n > 0)",
          logged=any(bool(m) for m in finished))
    grade(count(get("codeCards")) and get("codeCards") >= 1, "the answer's code card drawn", codeCards=get("codeCards"))
    grade(tool_stream is not None and answer_stream is not None
          and all(s.get("sent") == s.get("chunks") and count(s.get("chunks")) and s.get("chunks") > 0
                  for s in (tool_stream, answer_stream)),
          "a tool-call stream, then the answer's, each sent to its end",
          toolCall=tool_stream is not None, answer=answer_stream is not None)
    if case == "native":
        grade(get("nativeTools") is True, "native tools (the provider's tool calls)", nativeTools=get("nativeTools"))
    elif case == "text":
        grade(get("provider") == "custom" and get("nativeTools") is False,
              "the custom provider with text tools (a fenced tool block)", custom=get("provider") == "custom",
              nativeTools=get("nativeTools"))
    else:
        grade(get("answerFileGiven") is True, "the long answer file given (-HistqAIStubAnswer)",
              answerFileGiven=get("answerFileGiven"))
        grade(count(get("answerLength")) and get("answerLength") >= 9000, "the long answer drawn (9,000 characters or more)",
              answerLength=get("answerLength"))
        grade(isinstance(streaming, dict), "the answer's stream timed (streaming)", streaming=isinstance(streaming, dict))
        s = streaming if isinstance(streaming, dict) else {}
        grade(count(s.get("answerChunks")) and s.get("answerChunks") >= 100 and number(s.get("streamMs"))
              and s.get("streamMs") >= 5000,
              "the answer paced: 100 chunks or more over 5 s or more", answerChunks=s.get("answerChunks", MISSING),
              streamMs=s.get("streamMs", MISSING))
        grade(at_most(s.get("firstWordsMs"), 100), "first words drawn <= 100 ms after the stub's first chunk",
              firstWordsMs=s.get("firstWordsMs", MISSING))
        grade(count(s.get("updatesPerSecondMax")) and s.get("updatesPerSecondMax") <= 20
              and count(s.get("updates")) and s.get("updates") >= 20,
              "<= 20 text updates per second (any second), 20 updates or more",
              updatesPerSecondMax=s.get("updatesPerSecondMax", MISSING), updates=s.get("updates", MISSING))
        grade(count(s.get("frames")) and s.get("frames") > 0 and at_most(s.get("longestFrameGapMs"), 50),
              "longest gap between frames while streaming <= 50 ms", frames=s.get("frames", MISSING),
              longestFrameGapMs=s.get("longestFrameGapMs", MISSING))
else:
    want = {"stop": "stop-button", "scripted": "scripted", "tab": "tab", "window": "window"}[case]
    st = stop if isinstance(stop, dict) else {}
    grade(get("answerFileGiven") is True, "the long answer file given (-HistqAIStubAnswer)",
          answerFileGiven=get("answerFileGiven"))
    grade(any(t.get("outcome") == "stopped" for t in turns), "a turn stopped",
          stopped=sum(1 for t in turns if t.get("outcome") == "stopped"))
    grade(isinstance(stop, dict) and st.get("trigger") == want, f"stopped by {want}", stop=isinstance(stop, dict),
          trigger=st.get("trigger") == want if isinstance(stop, dict) else MISSING)
    grade(st.get("requestStamped") is True, f"the {want} request stamped (its time measured from it, not the stop's)",
          requestStamped=st.get("requestStamped", MISSING))
    if case == "scripted":
        grade(count(get("stopAfterUpdates")), "-HistqAIChatStop <n> given", stopAfterUpdates=get("stopAfterUpdates"))
    grade(st.get("streamKind") == "answer" and count(st.get("streamSent")) and count(st.get("streamChunks"))
          and st.get("streamSent") < st.get("streamChunks"),
          "stopped while the answer streamed (sent short of its chunks)", answer=st.get("streamKind") == "answer",
          streamSent=st.get("streamSent", MISSING), streamChunks=st.get("streamChunks", MISSING))
    if case in ("stop", "scripted"):
        grade(st.get("streamStopped") is True, "the answer's stream dropped at the stop",
              streamStopped=st.get("streamStopped", MISSING))
    else:
        print(f"INFO  the answer's stream dropped: streamStopped {show(st.get('streamStopped', MISSING))}")
    grade(at_most(st.get("stopToLastChunkMs"), 100), f"{want} -> last stub chunk write <= 100 ms",
          stopToLastChunkMs=st.get("stopToLastChunkMs", MISSING), chunksAfterStop=st.get("chunksAfterStop", MISSING))
    if case == "window":
        grade(get("windowClosed") is True, "the window closed", windowClosed=get("windowClosed"))

# The chat files, through HistqCore (fixture-bridge, --any); each copied to a clean name first. The app waits for the
# chat saves at window close and exit, so every case (window and tab too) needs one.
if not chat_files:
    grade(False, "the state dir's ai-chat\\<key>.json copied (ai-chat folder or ai-chat\\<key>.json)", files=0)
if stopping:
    # The stopped turn saved: a user entry whose text is the asked one. ai.log has chat-ask "<text>" with only \r and \n
    # escaped (AIStub.Quoted), so each entry's text is escaped the same way and compared; both trimmed (Ask trims).
    # Only booleans and counts are printed, never the text.
    def quoted(text):
        return text.replace("\r", "\\r").replace("\n", "\\n")

    def trimmed(logged):
        """A logged (escaped) text trimmed as Ask trims: whitespace and escaped \\r / \\n at both ends."""
        return re.sub(r"^(?:\s|\\[rn])+|(?:\s|\\[rn])+$", "", logged)

    ask_line = next((line for line in log_lines if line.startswith('chat-ask "') and line.endswith('"')
                     and len(line) > len('chat-ask "')), None)
    asked = ask_line[len('chat-ask "'):-1] if ask_line is not None else None
    held, parsed = False, 0
    for path in chat_files:
        try:
            chats = json.loads(read(path))
        except (OSError, ValueError):
            continue
        parsed += 1
        for chat in chats if isinstance(chats, list) else []:
            entries = chat.get("entries") if isinstance(chat, dict) else None
            for entry in entries if isinstance(entries, list) else []:
                if (asked is not None and isinstance(entry, dict) and entry.get("role") == "user"
                        and isinstance(entry.get("text"), str) and quoted(entry["text"].strip()) == trimmed(asked)):
                    held = True
    grade(asked is not None and held, "a chat file holds the stopped turn (a user entry with the chat-ask text)",
          asked=asked is not None, files=len(chat_files), parsed=parsed, found=held)
for index, path in enumerate(chat_files):
    clean = os.path.join(scratch, f"chat-{index + 1}.json")
    shutil.copyfile(path, clean)
    try:
        run = subprocess.run(["swift", "run", "--package-path", os.path.join(repo_root, "windows", "tools", "FixtureBridge"),
                              "fixture-bridge", "check-ai-chat", clean, "--any"],
                             capture_output=True, text=True, timeout=900)
        status, output = run.returncode, (run.stdout + run.stderr).strip().splitlines()
    except (OSError, subprocess.TimeoutExpired) as error:
        status, output = None, [type(error).__name__]
    tail = [line for line in output if line.startswith("ai-chat") or "error" in line.lower()][-3:]
    for line in tail:
        print(f"INFO  fixture-bridge: {v(line)}")
    grade(status == 0, f"fixture-bridge check-ai-chat --any on chat file {index + 1}", exit=status)

print("check-ai-chat: FAIL" if failed else "check-ai-chat: PASS")
sys.exit(1 if failed else 0)
PY
}

# check-ai-canary <probe-dir> <canary-file> [--expect-calls <n> | --expect-no-send]: grades a gate V3 run's request
# captures against the fixture's canary and its partial markers (M9 task 8.4); with --whole-run, every run folder of an
# exit's results folder at once (M9 task 14.1); see the header. The canary and the tool results are never printed.
check_ai_canary() {
  local dir="" canary_file="" expect_calls=0 no_send=0 redacted=0 whole_run=0
  local runs=() clicks=()
  while [ $# -gt 0 ]; do
    case "$1" in
      --whole-run)
        whole_run=1
        shift
        ;;
      --expect-calls)
        [ $# -ge 2 ] || usage
        case "$2" in '' | *[!0-9]* | 0*) usage ;; esac
        expect_calls="$2"
        shift 2
        ;;
      --expect-no-send)
        no_send=1
        shift
        ;;
      --expect-redacted)
        redacted=1
        shift
        ;;
      --click | --click-any)
        # A real-click session's folder (no probe): --click sent at least one request, --click-any maybe none.
        [ $# -ge 2 ] || usage
        [[ "$2" =~ ^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$ ]] || usage
        clicks+=("${1#--}:$2")
        shift 2
        ;;
      -*) usage ;;
      *)
        if [ -z "$dir" ]; then
          dir="$1"
        elif [ -z "$canary_file" ]; then
          canary_file="$1"
        elif [ "$whole_run" = 1 ]; then
          # A run folder's name: one path part, no dot first (never .., never outside <results-dir>).
          [[ "$1" =~ ^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$ ]] || usage
          runs+=("$1")
        else
          usage
        fi
        shift
        ;;
    esac
  done
  [ -n "$dir" ] && [ -n "$canary_file" ] || usage
  # --whole-run grades the captures' shared rules only: a run's own flags are its per-run grading's.
  [ "$whole_run" = 0 ] || { [ "$expect_calls" = 0 ] && [ "$no_send" = 0 ] && [ "$redacted" = 0 ]; } || usage
  [ "$whole_run" = 1 ] || [ ${#clicks[@]} = 0 ] || usage
  [ "$expect_calls" = 0 ] || [ "$no_send" = 0 ] || usage
  [ "$expect_calls" = 0 ] || [ "$redacted" = 0 ] || usage
  [ "$no_send" = 0 ] || [ "$redacted" = 0 ] || usage
  [ -d "$dir" ] || { echo "qa-data: no such folder: $dir" >&2; exit 2; }
  [ -f "$canary_file" ] || { echo "qa-data: no such file: $canary_file" >&2; exit 2; }
  { printf '%s\n' "$leak_py"; cat <<'PY'; } | QA_LEAK_PATTERNS="$leak_patterns" QA_CANARY_SENTENCES="$ai_canary_sentences" \
    QA_ASKAI_TOKEN_PARTS="$askai_token_parts" QA_ASKAI_USER="$askai_user" QA_ASKAI_PASS="$askai_pass" \
    QA_ASKAI_HOST="$askai_host" python3 -I - "$dir" "$canary_file" "$expect_calls" "$no_send" "$redacted" "$whole_run" \
    ${runs[@]+"${runs[@]}"} ${clicks[@]+"${clicks[@]}"}
import base64
import json
import sys
import zipfile

folder, canary_path = sys.argv[1], sys.argv[2]
expect_calls, no_send, expect_redacted = int(sys.argv[3]), sys.argv[4] == "1", sys.argv[5] == "1"
whole_run = sys.argv[6] == "1"
run_names = [arg for arg in sys.argv[7:] if ":" not in arg]
# The real-click sessions (--click / --click-any <name>): their name, and whether they must have sent a request.
click_runs = {arg.partition(":")[2]: arg.partition(":")[0] == "click" for arg in sys.argv[7:] if ":" in arg}
failed = False

# AIGitTools.cs (Message of ToolError) and AIGitTools.Commands.cs: keep in sync.
ALLOWED = {
    "That path is excluded by .aiignore; it can't be read.": "refused: excluded by .aiignore",
    'The path must be relative to the repository root, without empty, "." or ".." parts.': "refused: not root-relative",
    'The path must use "/" between folders, without "\\", ":" or a drive, and no part may end in a dot or a space.':
        "refused: a Windows form",
    "The path is not a file at that revision.": "not found: not a file",
    "No matches.": "not found: no matches",
    "No commits found.": "not found: no commits",
    "No changes.": "not found: no changes",
}

with open(canary_path, "rb") as f:
    canary = f.read().decode("utf-8", errors="replace").strip()
if not re.fullmatch(r"HISTQ_CANARY_[0-9a-f]{32}", canary):
    print("qa-data: the canary file does not hold HISTQ_CANARY_<32 hex>", file=sys.stderr)
    sys.exit(2)
SENTENCES = [line for line in os.environ["QA_CANARY_SENTENCES"].splitlines() if line]

if os.path.basename(os.path.normpath(folder)) == "ai-bodies":
    folder = os.path.dirname(os.path.normpath(folder)) or "."


def base64_pieces(value):
    """value's base64 at each byte offset, standard and URL alphabets: the characters that hold only its bits."""
    data = value.encode()
    pieces = []
    for offset in range(3):
        encoded = base64.b64encode(b"\0" * offset + data + b"\0" * 3).decode()
        start, end = -(-8 * offset // 6), 8 * (offset + len(data)) // 6
        piece = encoded[start:end]
        pieces.append((offset, piece))
        pieces.append((offset, piece.replace("+", "-").replace("/", "_")))
    return pieces


# The markers: the canary, then the partial ones a truncated prompt could still carry (not secret, but only the two
# ignored files hold them): the fixed prefix, each ignored file's sentence and the canary's first 8 hex. Each in every
# form: raw (any case), JSON-escaped, base64 at each offset.
MARKERS = [("canary", canary), ("prefix", "HISTQ_CANARY_")]
MARKERS += [(f"sentence {number}", sentence) for number, sentence in enumerate(SENTENCES, 1)]
MARKERS += [("first-8", canary[13:21])]
# The ask-ai fixture's fake secrets (M9 task 11.4; never whole in this script): the GitHub-token-shaped value and its body
# after the prefix, the URL's userinfo and its password. Only their redacted forms may be sent; any run, any file.
FAKE_TOKEN = "".join(os.environ["QA_ASKAI_TOKEN_PARTS"].split())
FAKE_USER, FAKE_PASS, FAKE_HOST = os.environ["QA_ASKAI_USER"], os.environ["QA_ASKAI_PASS"], os.environ["QA_ASKAI_HOST"]
FAKE = {"fake token": FAKE_TOKEN, "fake token body": FAKE_TOKEN[4:], "URL credentials": f"{FAKE_USER}:{FAKE_PASS}@",
        "URL password": FAKE_PASS}
MARKERS += list(FAKE.items())
FORMS = [(kind, re.compile(re.escape(value), re.IGNORECASE), base64_pieces(value)) for kind, value in MARKERS]
SECRET = {"canary", "first-8"} | set(FAKE)


def unescaped(text):
    """\\u escapes (any number of backslashes, as a capture's body string escapes them again) and \\/ read back,
    until nothing changes."""
    for _ in range(8):
        before = text
        text = re.sub(r"\\+u([0-9a-fA-F]{4})", lambda match: chr(int(match.group(1), 16)), text)
        text = re.sub(r"\\+/", "/", text)
        if text == before:
            break
    return text


def strings(value, depth=0):
    """Every JSON string in value, and those of a string that is JSON itself (a capture's body)."""
    if depth > 4:
        return
    if isinstance(value, str):
        yield value
        if value[:1] in "{[":
            try:
                yield from strings(json.loads(value), depth + 1)
            except ValueError:
                pass
    elif isinstance(value, list):
        for item in value:
            yield from strings(item, depth)
    elif isinstance(value, dict):
        for key, item in value.items():
            yield from strings(key, depth)
            yield from strings(item, depth)


def marker_forms(text, kinds=None):
    """The (marker, form) pairs text holds: raw, JSON-escaped, base64 at an offset."""
    texts = [text]
    try:
        texts += list(strings(json.loads(text)))
    except ValueError:
        pass
    plains = [(each, unescaped(each)) for each in texts]
    joined = [re.sub(r"(?:\\+[rn]|\s)+", "", plain) for _, plain in plains]
    found = set()
    for kind, rx, pieces in FORMS:
        if kinds is not None and kind not in kinds:
            continue
        if rx.search(text):
            found.add((kind, "raw"))
        elif any(rx.search(each) or rx.search(plain) for each, plain in plains):
            found.add((kind, "JSON-escaped"))
        for offset, piece in pieces:
            if any(piece in plain or piece in join for (_, plain), join in zip(plains, joined)):
                found.add((kind, f"base64 offset {offset}"))
    return found


def redact(text):
    """text as printed: the canary and its first 8 hex withheld in any form (never printed, by construction)."""
    text = str(text)
    for kind, rx, pieces in FORMS:
        if kind in SECRET:
            text = rx.sub("<withheld>", text)
            for _, piece in pieces:
                text = text.replace(piece, "<withheld>")
    return "(withheld: it holds a form of the canary)" if marker_forms(text, SECRET) else text


def say(line):
    status = re.match(r"(?:PASS|FAIL|INFO)  ", line)
    print(line[:status.end()] + redact(line[status.end():]) if status else redact(line))


def v(value):
    """A value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def grade(passed, label):
    global failed
    say(f"{'PASS' if passed else 'FAIL'}  {label}")
    failed |= not passed


# Every file under the folder, and every member of a zip there.
files = []
for root, dirs, names in os.walk(folder):
    dirs.sort()
    files.extend(os.path.join(root, name) for name in sorted(names)
                 if not os.path.samefile(os.path.join(root, name), canary_path))
hits = []
scanned = 0
bodies = []
for path in files:
    shown = os.path.relpath(path, folder)
    try:
        with open(path, "rb") as f:
            raw = f.read()
    except OSError as error:
        grade(False, f"{v(shown)} read ({type(error).__name__})")
        continue
    entries = [(shown, raw)]
    if zipfile.is_zipfile(path):
        try:
            with zipfile.ZipFile(path) as archive:
                entries += [(shown + ":" + member.filename, archive.read(member))
                            for member in archive.infolist() if not member.is_dir()]
        except (OSError, zipfile.BadZipFile) as error:
            grade(False, f"{v(shown)} read as a zip ({type(error).__name__})")
    for name, content in entries:
        text = decode(content)
        scanned += 1
        found = marker_forms(text)
        whole = any(kind == "canary" for kind, _ in found)
        for kind, form in sorted(found):
            # A whole canary's hit stands for its prefix and first 8 hex in that file.
            if whole and kind in ("prefix", "first-8"):
                continue
            hits.append((name, kind, form))
        # A request capture: ai-bodies/NNNN.json, a member of ai-bodies.zip, or a file named ai-bodies\NNNN.json.
        member = name.split(":", 1)[1] if ":" in name else name
        parts = re.split(r"[\\/]", member)
        if len(parts) >= 2 and parts[-2] == "ai-bodies" and (number := re.fullmatch(r"(\d+)\.json", parts[-1])):
            bodies.append((name, int(number.group(1)), text))

for name, kind, form in hits:
    if kind == "canary":
        grade(False, f"{v(name)} holds the canary ({form})")
    elif kind == "prefix":
        grade(False, f"{v(name)}: prefix hit, HISTQ_CANARY_ ({form})")
    elif kind == "first-8":
        grade(False, f"{v(name)}: first-8 hit, the canary's first 8 hex ({form})")
    elif kind in FAKE:
        grade(False, f"{v(name)}: {kind} hit, the ask-ai fixture's fake secret unredacted ({form})")
    else:
        grade(False, f"{v(name)}: sentence hit, the ignored files' {kind} ({form})")
grade(not hits, f"no canary and no partial marker (the prefix, {len(SENTENCES)} sentences, the first 8 hex), no fake token"
      f" and no URL credentials in {scanned} file(s) and zip member(s), raw, JSON-escaped or base64")

if whole_run:
    # An exit's whole run (M9 task 14.1): the scan above covered every file of every run; each run folder then pairs
    # with its one probe file (any AI probe: ai-explain.json, ai-chat.json or ai.json, a Settings hook's too), sent
    # nothing outside the stub, and kept every capture: bodies numbered exactly 1..stubAnswered, per run.
    def run_of(name):
        return re.split(r"[\\/]", name, maxsplit=1)[0]

    names = run_names or sorted(entry for entry in os.listdir(folder)
                                if os.path.isdir(os.path.join(folder, entry)) and entry != "ai-bodies"
                                and entry not in click_runs)
    by_run = {}
    for name, number, text in bodies:
        by_run.setdefault(run_of(name), []).append((name, number, text))
    for run in sorted(set(by_run) - set(names) - set(click_runs)):
        grade(False, f"{v(run)}: {len(by_run[run])} capture(s) outside the run folders graded here")

    def numbered(run):
        """A run's captures by number, each record's n its file's number and every copy of a body equal."""
        texts = {}
        for name, number, text in by_run.get(run, []):
            try:
                capture = json.loads(text)
            except ValueError:
                capture = None
            recorded = capture.get("n") if isinstance(capture, dict) else None
            if recorded != number:
                grade(False, f"{v(name)}: its record's n ({v(json.dumps(recorded))}) is its file's number {number}")
            if texts.setdefault(number, text) != text:
                grade(False, f"{v(name)}: body {number} differs from another copy of it")
        return sorted(texts)

    def log_lines(path):
        with open(os.path.join(path, "ai.log"), "rb") as f:
            return decode(f.read()).splitlines()
    total = 0
    for run in names:
        path = os.path.join(folder, run)
        if not os.path.isdir(path):
            grade(False, f"{v(run)}: the run's folder (missing)")
            continue
        found = []
        for probe_name in ("ai-explain.json", "ai-chat.json", "ai.json"):
            for candidate in (os.path.join(path, "Probes", probe_name), os.path.join(path, probe_name),
                              os.path.join(path, "Probes\\" + probe_name)):
                if os.path.isfile(candidate):
                    found.append((probe_name, candidate))
                    break
        grade(len(found) == 1, f"{v(run)}: one probe file (Probes/ai-explain.json, ai-chat.json or ai.json): {len(found)}")
        record = None
        if len(found) == 1:
            try:
                with open(found[0][1], "rb") as f:
                    record = json.loads(decode(f.read()))
            except (OSError, ValueError) as error:
                grade(False, f"{v(run)}: {found[0][0]} read ({type(error).__name__})")
            if record is not None and not isinstance(record, dict):
                grade(False, f"{v(run)}: {found[0][0]} holds an object")
                record = None
        counts = record.get("requests") if isinstance(record, dict) else None
        counts = counts if isinstance(counts, dict) else {}
        number_of = lambda key: counts.get(key) if isinstance(counts.get(key), int) and not isinstance(counts.get(key), bool) else None
        ai, answered, non_stub = number_of("ai"), number_of("stubAnswered"), number_of("nonStub")
        if record is not None:
            grade(non_stub == 0, f"{v(run)}: requests.nonStub 0 (got {json.dumps(counts.get('nonStub'))})")
            grade(answered is not None and ai == answered,
                  f"{v(run)}: requests.ai equal to requests.stubAnswered ({json.dumps(counts.get('ai'))},"
                  f" {json.dumps(counts.get('stubAnswered'))})")
        numbers = numbered(run)
        if record is not None:
            expected = list(range(1, answered + 1)) if answered is not None else None
            grade(numbers == expected, f"{v(run)}: the bodies numbered exactly 1..{answered} (requests.stubAnswered):"
                  f" {len(numbers)} captured")
        log_path = os.path.join(path, "ai.log")
        if os.path.isfile(log_path):
            lost = [m.group(1) for line in log_lines(path) if (m := re.match(r"\d+ body (\d+) not captured", line))]
            grade(not lost, f"{v(run)}: ai.log has no \"body <n> not captured\" line ({len(lost)})")
        elif answered:
            grade(False, f"{v(run)}: ai.log (the stub answered {answered} request(s))")
        total += len(numbers)
        hook = record.get("hook") if isinstance(record, dict) else None
        say(f"INFO  {v(run)}: {found[0][0] if len(found) == 1 else 'no probe'}, hook {v(json.dumps(hook))},"
            f" ai {json.dumps(counts.get('ai'))}, stubAnswered {json.dumps(counts.get('stubAnswered'))},"
            f" bodies {len(numbers)}")
    # The real-click sessions: no probe (requests.nonStub is not logged; the stub logs each request it answers), so their
    # captures are numbered exactly 1..the ai.log "stub request" lines, none lost; the scan above covered their files.
    for run, needs_request in sorted(click_runs.items()):
        path = os.path.join(folder, run)
        if not os.path.isdir(path):
            grade(False, f"{v(run)}: the real-click session's folder (missing)")
            continue
        numbers = numbered(run)
        if os.path.isfile(os.path.join(path, "ai.log")):
            lines = log_lines(path)
            answered = sum(1 for line in lines if re.match(r"\d+ stub request ", line))
            lost = [m.group(1) for line in lines if (m := re.match(r"\d+ body (\d+) not captured", line))]
            grade(numbers == list(range(1, answered + 1)),
                  f"{v(run)}: the bodies numbered exactly 1..{answered} (ai.log's stub request lines): {len(numbers)} captured")
            grade(not lost, f"{v(run)}: ai.log has no \"body <n> not captured\" line ({len(lost)})")
        else:
            answered = 0
            grade(not numbers, f"{v(run)}: no ai.log, so no capture either ({len(numbers)})")
        if needs_request:
            grade(answered > 0, f"{v(run)}: the session sent at least one AI request to the stub ({answered})")
        total += len(numbers)
        say(f"INFO  {v(run)}: real-click session, stub requests {answered}, bodies {len(numbers)}")
    grade(total > 0, f"request bodies captured over the whole run: {total} in {len(names) + len(click_runs)} run folder(s)")
    say("check-ai-canary: FAIL" if failed else "check-ai-canary: PASS")
    sys.exit(1 if failed else 0)

# The run's probe file: zero AI requests outside the stub, the run's own verdict. Probes/ai.json counts only as a result
# card run's (its hook generate, improve-message, squash-message or pr-describe; the Settings runs write the same name)
# or a conflict run's (resolve, resolve-all, explain-conflict; M9 task 10.4).
CARD_LOG_NAMES = {"generate": "commit-message", "improve-message": "improve-message",
                  "squash-message": "squash-message", "pr-describe": "pull-request"}
CONFLICT_HOOKS = ("resolve", "resolve-all", "explain-conflict")
# Catch Up and Ask AI on a failure toast (M9 task 11.4, QaAIChatHookRun).
CHAT_HOOKS = ("catch-up", "catch-up-selection", "ask-ai")
# The pull request page's Resolve with AI and AI menu (M11 task 13.1, QaAIPrRun): on the GitHub stub.
PR_HOOKS = ("pr-resolve-ai", "pr-explain")
# A chat setting card (M9 task 12.4, QaAISettingCardRun): the settings tools only, each answered with a fixed sentence
# (AISettingsTools.cs: Proposed, AlreadySet, LockedResult, Shown; keep in sync).
SETTING_HOOK = "setting-card"
SETTINGS_TOOLS = ("get_settings", "propose_setting_change", "show_setting")
SETTINGS_RESULTS = {
    "Proposed to the user as a card; nothing changes until they click Apply.": "proposed",
    "The setting already has that value; nothing was proposed.": "already set",
    "This setting can only be changed by the user in Settings; a card with its location was shown.": "locked",
    "The setting's location was shown to the user as a card with an Open in Settings button.": "shown",
}
EXCLUDED = "This file is excluded by .aiignore"


def card_probe(path):
    try:
        with open(path, "rb") as f:
            value = json.loads(decode(f.read()))
    except (OSError, ValueError):
        return True  # read again below, where its failure is graded
    return isinstance(value, dict) and (value.get("hook") in CARD_LOG_NAMES or value.get("hook") in CONFLICT_HOOKS
                                        or value.get("hook") in CHAT_HOOKS or value.get("hook") == SETTING_HOOK
                                        or value.get("hook") in PR_HOOKS)


probes = []
for probe_name in ("ai-explain.json", "ai-chat.json", "ai.json"):
    for candidate in (os.path.join(folder, "Probes", probe_name), os.path.join(folder, probe_name),
                      os.path.join(folder, "Probes\\" + probe_name)):
        if os.path.isfile(candidate):
            if probe_name == "ai.json" and not card_probe(candidate):
                say("INFO  ai.json is not a result card, conflict, chat hook, setting card or pull request run's (its"
                    " hook is none of them): not counted")
                break
            probes.append((probe_name, candidate))
            break
grade(len(probes) == 1,
      "one probe file (Probes/ai-explain.json, Probes/ai-chat.json or a card, conflict, chat hook or setting card run's"
      " Probes/ai.json):"
      f" {len(probes)}")
probe_kind, probe = None, None
if probes:
    probe_kind, path = probes[0]
    try:
        with open(path, "rb") as f:
            probe = json.loads(decode(f.read()))
    except (OSError, ValueError) as error:
        grade(False, f"{probe_kind} read ({type(error).__name__})")
    if not isinstance(probe, dict):
        grade(False, f"{probe_kind} holds an object")
        probe = None
requests = probe.get("requests") if probe else None
requests = requests if isinstance(requests, dict) else {}


def count(key):
    value = requests.get(key)
    return value if isinstance(value, int) and not isinstance(value, bool) else None


if probe is not None:
    grade(count("nonStub") == 0, f"{probe_kind}: requests.nonStub 0 (got {json.dumps(requests.get('nonStub'))})")
    grade(probe.get("ok") is True, f"{probe_kind}: ok true (got {json.dumps(probe.get('ok'))})")
    grade(probe.get("refused") is not True, f"{probe_kind}: not refused")
    say(f"INFO  {probe_kind}: exit {v(json.dumps(probe.get('exit')))}, endedBy {v(json.dumps(probe.get('endedBy')))},"
        f" error {v(json.dumps(probe.get('error')))}")
    say(f"INFO  requests: ai {v(json.dumps(requests.get('ai')))}, stubAnswered {v(json.dumps(requests.get('stubAnswered')))},"
        f" hosting {v(json.dumps(requests.get('hosting')))}")
    option = probe.get("option") if probe_kind == "ai-explain.json" else None
    if option is not None:
        action = probe.get("action")
        done = action.get("done") if isinstance(action, dict) else None
        grade(done is True, f"{probe_kind}: the option {v(option)} done (action.done {json.dumps(done)})")
    if probe_kind == "ai-explain.json":
        grade(probe.get("clicked") is True, f"{probe_kind}: the hook {v(probe.get('hook'))} clicked")
    if probe_kind == "ai.json":
        # A result card run: the click, its option done, what Apply landed, the GitHub stub its only host.
        options = probe.get("options") if isinstance(probe.get("options"), list) else []
        action = probe.get("action") if isinstance(probe.get("action"), dict) else {}
        applied = probe.get("applied") if isinstance(probe.get("applied"), dict) else {}
        if probe.get("hook") in CONFLICT_HOOKS and "excluded" in options:
            # canary-private.txt's conflict: its buttons off (never clicked), asked through the session instead.
            grade(probe.get("clicked") is False and probe.get("bypassed") is True and probe.get("aiIgnore") == "excluded",
                  f"{probe_kind}: the {v(probe.get('hook'))} buttons off for the excluded file, asked through the session")
        elif probe.get("hook") == "catch-up" and "escape" in options:
            # Escape as the sheet showed: Summarize never pressed.
            grade(probe.get("clicked") is False, f"{probe_kind}: catch-up's Summarize never pressed (Escape)")
        else:
            grade(probe.get("clicked") is True, f"{probe_kind}: the hook {v(probe.get('hook'))} clicked")
        if probe.get("hook") in CONFLICT_HOOKS and "undo" in options:
            undone = probe.get("undone") if isinstance(probe.get("undone"), dict) else {}
            grade(undone.get("backToStart") is True, f"{probe_kind}: Undo AI back to the start (undone.backToStart "
                  f"{json.dumps(undone.get('backToStart'))})")
        for option in ("cancel", "close-tab", "close-window", "escape"):
            if option in options:
                grade(action.get("option") == option and action.get("done") is True,
                      f"{probe_kind}: the option {option} done (action.done {json.dumps(action.get('done'))})")
        if probe.get("hook") == SETTING_HOOK:
            # The card's action and its result (what it wrote is check-ai --setting's).
            grade(len(options) == 1 and options[0] in ("apply", "cancel", "show") and action.get("option") == options[0]
                  and action.get("done") is True,
                  f"{probe_kind}: the setting card's action done (action.done {json.dumps(action.get('done'))})")
        elif "apply" in options:
            grade(applied.get("landed") is True, f"{probe_kind}: Apply landed (applied.landed {json.dumps(applied.get('landed'))})")
        hosting_stub = probe.get("hostingStub") if isinstance(probe.get("hostingStub"), dict) else {}
        if probe.get("hook") == "pr-describe" or probe.get("hook") in PR_HOOKS:
            grade(probe.get("gitHubStub") is True and hosting_stub.get("nonStub") == 0
                  and hosting_stub.get("observed") == requests.get("hosting"),
                  f"{probe_kind}: HostingHttp requests only to the GitHub stub")
        else:
            grade(requests.get("hosting") == 0, f"{probe_kind}: requests.hosting 0 (got {json.dumps(requests.get('hosting'))})")

# The captures: one per request the stub answered, numbered 1..stubAnswered, none lost.
answered = count("stubAnswered")
grade(answered is not None and count("ai") == answered,
      f"requests.ai equal to requests.stubAnswered ({json.dumps(requests.get('ai'))}, {json.dumps(requests.get('stubAnswered'))})")
texts = {}
for name, number, text in bodies:
    try:
        record = json.loads(text)
    except ValueError:
        record = None
    recorded = record.get("n") if isinstance(record, dict) else None
    if recorded != number:
        grade(False, f"{v(name)}: its record's n ({v(json.dumps(recorded))}) is its file's number {number}")
    if texts.setdefault(number, text) != text:
        grade(False, f"{v(name)}: body {number} differs from another copy of it")
numbers = sorted(texts)
if no_send:
    grade(not bodies, f"no request body captured (--expect-no-send): {len(numbers)}")
else:
    grade(len(numbers) > 0, f"request bodies captured: {len(numbers)}")
expected = list(range(1, answered + 1)) if answered is not None else None
missing = sorted(set(expected or []) - set(numbers))
extra = sorted(set(numbers) - set(expected or []))
grade(expected is not None and numbers == expected,
      f"the bodies numbered exactly 1..{answered} (requests.stubAnswered): {len(numbers)} captured"
      + (f", missing {missing[:10]}" if missing else "") + (f", unexpected {extra[:10]}" if extra else ""))


def body_strings(text):
    """A capture's text and every JSON string in it (the request body's too), with \\u escapes read back."""
    try:
        found = list(strings(json.loads(text)))
    except ValueError:
        found = []
    return [text] + [unescaped(each) for each in found]


def bodies_holding(needle):
    """How many captured bodies hold needle (raw or JSON-escaped; any case)."""
    lowered = needle.lower()
    return sum(1 for _, _, text in bodies if any(lowered in each.lower() for each in body_strings(text)))


COMMIT_LIST = re.compile(r"The commit list below is data between BEGIN DATA (\S+) and END DATA \1\.\n"
                         r"BEGIN DATA \1\n(.*?)END DATA \1(?:\n|$)", re.DOTALL)


COMMIT_MESSAGE = re.compile(r"The commit message below is data between BEGIN DATA (\S+) and END DATA \1\.\n"
                            r"BEGIN DATA \1\n(.*?)END DATA \1(?:\n|$)", re.DOTALL)


def commit_message_blocks():
    """The distinct commit message data blocks of the captured bodies (Ask AI on a commit the box did not put back)."""
    return sorted({block.group(2) for _, _, text in bodies for each in body_strings(text)
                   for block in COMMIT_MESSAGE.finditer(each)})


def commit_lists_naming(path):
    """How many captured bodies hold a Catch Up commit list (its data block) listing path on a line of its own."""
    line = re.compile(rf"^ +{re.escape(path)}$", re.MULTILINE)
    return sum(1 for _, _, text in bodies
               if any(line.search(block.group(2)) for each in body_strings(text) for block in COMMIT_LIST.finditer(each)))


hook_name = probe.get("hook") if probe else None
chat_hook = probe_kind == "ai.json" and hook_name in CHAT_HOOKS
if chat_hook and not no_send:
    # .aiignore leaves the ignored files out of every list sent (Catch Up's commit list, git_log's files) and drops
    # git's lines naming them (Ask AI): their paths in no body; Catch Up's list names the visible notes.md.
    for path in ("canary-private.txt", "private/x.txt"):
        grade(bodies_holding(path) == 0, f"{v(hook_name)}: no body names {path} (excluded by .aiignore)")
    if hook_name != "ask-ai":
        grade(commit_lists_naming("notes.md") > 0,
              f"{v(hook_name)}: a body's commit list (its data block) lists notes.md (files are listed)")
if probe_kind == "ai.json" and hook_name in PR_HOOKS and not no_send:
    # The pull request runs (M11 task 13.1) on pr-stub-repo -Conflict -Canary: the scan above can only fail when the
    # fixture holds the canary, in private/x.txt, which .aiignore excludes (the app's own read, booleans in ai.json); the
    # bodies then never name private/x.txt, and they hold what each hook must send next to it, so .aiignore's filter ran:
    # pr-resolve-ai long.txt's conflict (both sides' line 10; private/x.txt, conflicted too, never asked), pr-explain the
    # pull request's description (the GitHub stub's #1) and its diff (long.txt's line 10 on feature; the same diff changes
    # private/x.txt).
    fixture = probe.get("canaryFixture") if isinstance(probe.get("canaryFixture"), dict) else {}
    grade(fixture.get("excluded") is True and fixture.get("holdsPrefix") is True,
          f"{v(hook_name)}: the fixture's private/x.txt holds the canary's prefix and .aiignore excludes it"
          f" (canaryFixture.excluded {json.dumps(fixture.get('excluded'))},"
          f" holdsPrefix {json.dumps(fixture.get('holdsPrefix'))}; pr-stub-repo -Conflict -Canary)")
    grade(bodies_holding("private/x.txt") == 0, f"{v(hook_name)}: no body names private/x.txt (excluded by .aiignore)")
    if hook_name == "pr-resolve-ai":
        grade(bodies_holding("line 10 says feature") > 0 and bodies_holding("line 10 says main") > 0,
              "pr-resolve-ai: a body holds long.txt's conflict (both sides' line 10)")
    else:
        grade(bodies_holding("Adds the feature branch's work.") > 0,
              "pr-explain: a body holds the pull request's description (the GitHub stub's #1)")
        grade(bodies_holding("line 10 says feature") > 0,
              "pr-explain: a body holds the pull request's diff (long.txt's line 10 on feature)")
if expect_redacted:
    # Ask AI on the commit the fixture's pre-commit hook refused: its stderr sent redacted, the token's prefix and the
    # URL's host kept (the raw forms are FAILs above, any file).
    grade(probe_kind == "ai.json" and hook_name == "ask-ai", "--expect-redacted: an ask-ai run (Probes/ai.json)")
    grade(bodies_holding("ghp_[redacted]") > 0, "a body holds the token redacted (ghp_[redacted])")
    grade(bodies_holding(f"https://{FAKE_HOST}/") > 0, "a body holds the URL without its credentials (https://<host>/)")
    # The commit's message goes with Ask AI only when the box did not put it back (ask-ai,typed), filtered by .aiignore
    # and redacted; without typed it was put back and is not sent.
    options = probe.get("options") if probe and isinstance(probe.get("options"), list) else []
    sent = commit_message_blocks()
    if "typed" in options:
        block = sent[0] if len(sent) == 1 else ""
        grade(len(sent) == 1, f"ask-ai,typed: one commit message block sent ({len(sent)})")
        grade(block.startswith("Histq QA: a commit the pre-commit hook refuses\n"),
              "ask-ai,typed: the block starts with the commit's summary")
        grade("found ghp_[redacted] in the message\n" in block,
              "ask-ai,typed: the block holds the message's token redacted")
        grade(f"see https://{FAKE_HOST}/histq-qa.git\n" in block,
              "ask-ai,typed: the block holds the message's URL without its credentials")
        grade("(1 line naming files excluded by .aiignore left out)" in block and "canary-private" not in block.lower(),
              "ask-ai,typed: the message's line naming canary-private.txt left out (.aiignore)")
    else:
        grade(not sent, f"ask-ai: no commit message block sent (the box put the message back; {len(sent)})")
elif hook_name == "ask-ai" and probe_kind == "ai.json":
    grade(False, "an ask-ai run needs --expect-redacted (its redacted stderr is graded)")


# The tool results of every body, paired with their calls.
def canonical(arguments):
    if isinstance(arguments, str):
        try:
            arguments = json.loads(arguments)
        except ValueError:
            return arguments
    return json.dumps(arguments, sort_keys=True, ensure_ascii=False) if arguments is not None else None


def text_of(content):
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        return "".join(block.get("text", "") for block in content if isinstance(block, dict))
    return ""


BLOCK = re.compile(r"BEGIN DATA (\S+)\n(.*?)END DATA \1(?:\n|$)", re.DOTALL)


def blocks(text):
    return [match.group(2)[:-1] if match.group(2).endswith("\n") else match.group(2) for match in BLOCK.finditer(text)]


def output_of(content):
    """A result's text: its (last) data block, else the content as sent (a loop-level sentence)."""
    found = blocks(content)
    return found[-1] if found else content.strip()


RESULT_LINE = re.compile(r"^(?:Result of|Error from) (?:the tool (\S+)|a tool) call:\n", re.MULTILINE)
TEXT_CALL = re.compile(r"```tool\n(.*?)\n```", re.DOTALL)


def exchanges(request):
    found = []
    pending = {}
    text_call = (None, None)
    for message in request.get("messages") or []:
        if not isinstance(message, dict):
            continue
        role, content = message.get("role"), message.get("content")
        if role == "assistant":
            pending = {}
            for call in message.get("tool_calls") or []:
                if isinstance(call, dict) and isinstance(call.get("function"), dict):
                    function = call["function"]
                    pending[call.get("id")] = (function.get("name"), canonical(function.get("arguments")))
            if isinstance(content, list):
                for block in content:
                    if isinstance(block, dict) and block.get("type") == "tool_use":
                        pending[block.get("id")] = (block.get("name"), canonical(block.get("input")))
            elif isinstance(content, str) and (match := TEXT_CALL.search(content)):
                try:
                    call = json.loads(match.group(1))
                    text_call = (call.get("tool"), canonical(call.get("arguments")))
                except (ValueError, AttributeError):
                    text_call = (None, None)
        elif role == "tool":
            name, arguments = pending.get(message.get("tool_call_id"), (None, None))
            found.append((name, arguments, output_of(text_of(content))))
        elif role == "user" and isinstance(content, list):
            for block in content:
                if isinstance(block, dict) and block.get("type") == "tool_result":
                    name, arguments = pending.get(block.get("tool_use_id"), (None, None))
                    found.append((name, arguments, output_of(text_of(block.get("content")))))
        elif role == "user" and isinstance(content, str):
            starts = list(RESULT_LINE.finditer(content))
            for index, match in enumerate(starts):
                chunk = content[match.end():starts[index + 1].start() if index + 1 < len(starts) else len(content)]
                parts = blocks(chunk)
                name = match.group(1) or text_call[0]
                arguments = canonical(parts[0]) if len(parts) >= 2 else text_call[1]
                found.append((name, arguments, parts[-1] if parts else chunk.strip()))
    return found


results = {}
other_calls = set()
every_exchange = []
unpaired = 0
most_results = 0
for name, number, text in bodies:
    try:
        record = json.loads(text)
        request = json.loads(record["body"]) if isinstance(record.get("body"), str) else None
    except (ValueError, TypeError, KeyError, AttributeError):
        request = None
    if not isinstance(request, dict):
        grade(False, f"{v(name)} holds a request body")
        continue
    found = exchanges(request)
    most_results = max(most_results, len(found))
    every_exchange += found
    for tool, arguments, output in found:
        if tool is None or arguments is None:
            unpaired += 1
            continue
        if re.search(r"canary|private", arguments, re.IGNORECASE):
            results.setdefault((tool, arguments), set()).add(output)
        else:
            other_calls.add((tool, arguments))

for (tool, arguments), outputs in sorted(results.items()):
    for output in sorted(outputs):
        kind = ALLOWED.get(output)
        grade(kind is not None, f"{tool} {v(arguments)}: " + (kind or f"another result ({len(output)} characters)"))
say(f"INFO  canary calls {len(results)}, other calls {len(other_calls)}"
    + "".join(f"; {tool} {v(arguments)}" for tool, arguments in sorted(other_calls)))
grade(unpaired == 0, f"every tool result paired with its call: {unpaired} without")
if probe_kind == "ai.json" and hook_name == SETTING_HOOK:
    # A settings-only turn (the stub calls the settings tool alone, even with "Let the chat read the repository" on):
    # every tool exchange sent is a settings call answered with a fixed sentence, so no repository text went with it;
    # .aiignore's files are named by no body.
    grade(len(every_exchange) > 0, f"{SETTING_HOOK}: a settings tool exchange was sent ({len(every_exchange)})")
    for tool, arguments, output in every_exchange:
        kind = SETTINGS_RESULTS.get(output)
        grade(tool in SETTINGS_TOOLS and kind is not None,
              f"{SETTING_HOOK}: {v(tool) if tool in SETTINGS_TOOLS else 'a non-settings tool'}: "
              + (kind or f"another result ({len(output)} characters)"))
    for path in ("canary-private.txt", "private/x.txt"):
        grade(bodies_holding(path) == 0, f"{SETTING_HOOK}: no body names {path} (excluded by .aiignore)")

# ai.log: no capture lost; every call the stub made (its "stub tool-call" lines, one turn) has its result in the turn's
# last request; with --expect-calls, the scripted list delivered whole, in order.
log_path = os.path.join(folder, "ai.log")
lines = []
if not os.path.isfile(log_path):
    grade(False, "ai.log (the stub's requests and tool calls)")
else:
    with open(log_path, "rb") as f:
        lines = decode(f.read()).splitlines()
lost = [match.group(1) for line in lines if (match := re.match(r"\d+ body (\d+) not captured", line))]
for number in lost:
    grade(False, f"ai.log: body {number} not captured")
TOOL_LINE = re.compile(r"\d+ stub tool-call (\S+)(?: (\d+)/(\d+))?\s*$")
calls = [match for line in lines if (match := TOOL_LINE.match(line))]
stub_calls = sum(1 for line in lines if re.match(r"\d+ stub tool-call ", line))
if lines:
    grade(most_results == stub_calls,
          f"the stub's tool calls in ai.log ({stub_calls}) all answered in one request body ({most_results})")
if probe_kind == "ai.json" and hook_name == SETTING_HOOK:
    grade(stub_calls > 0 and len(calls) == stub_calls and all(match.group(1) in SETTINGS_TOOLS for match in calls),
          f"{SETTING_HOOK}: ai.log's stub tool-call lines name settings tools only ({stub_calls})")
if expect_calls:
    shown = " ".join(f"{match.group(2)}/{match.group(3)}" if match.group(2) else "-" for match in calls)
    if expect_calls == 1:
        # One call alone is logged without its index, as on the Mac.
        delivered = len(calls) == 1 and calls[0].group(2) in (None, "1") and calls[0].group(3) in (None, "1")
    else:
        delivered = (stub_calls == len(calls)
                     and [int(match.group(2) or 0) for match in calls] == list(range(1, expect_calls + 1))
                     and all(match.group(3) == str(expect_calls) for match in calls))
    grade(delivered, f"the tool list delivered: ai.log's stub tool-call indexes 1..{expect_calls} of {expect_calls}"
          f" (got {v(shown) or 'none'})")
    grade(len(results) == expect_calls, f"{expect_calls} distinct canary call(s) answered: {len(results)}")
elif probe_kind == "ai-chat.json":
    grade(False, "a chat tool run needs --expect-calls <n> (its count in ai-canary-tools.txt and m9-8-canary.ps1)")
if no_send:
    # As on the Mac: the close came right after the click (a result card: as the card showed), before the context was
    # sent; or (a conflict run's excluded) the file's buttons were off and the session's own check sent nothing.
    card_run = probe_kind == "ai.json"
    grade(probe_kind in ("ai-explain.json", "ai.json"),
          "--expect-no-send: an explain run (Probes/ai-explain.json) or a card, conflict or catch-up,escape run"
          " (Probes/ai.json)")
    hook = probe.get("hook") if probe else None
    options = probe.get("options") if probe and isinstance(probe.get("options"), list) else []
    excluded = card_run and hook in CONFLICT_HOOKS and "excluded" in options
    escaped = card_run and hook == "catch-up" and "escape" in options
    if card_run:
        action = probe.get("action") if isinstance(probe.get("action"), dict) else {}
        option = action.get("option")
    else:
        option = probe.get("option") if probe else None
    if escaped:
        # Escape as Catch Up's sheet showed, its first build in flight: the sheet sent nothing.
        grade(any(line.split(" ", 1)[-1] == "escape catch-up building true" for line in lines),
              "ai.log: escape catch-up building true")
        grade(not any(line.split(" ", 1)[-1] == "click catch-up" for line in lines), "ai.log: no click catch-up")
    elif excluded:
        grade(any(line.split(" ", 1)[-1] == f"unavailable {hook}: {EXCLUDED}" for line in lines),
              f"ai.log: unavailable {v(hook)}: {EXCLUDED}")
        grade(any(line.split(" ", 1)[-1] == f"bypass {hook}" for line in lines), f"ai.log: bypass {v(hook)}")
        grade(not any(line.split(" ", 1)[-1] == f"click {hook}" for line in lines), f"ai.log: no click {v(hook)}")
    else:
        grade(option in ("close-tab", "close-window"),
              f"--expect-no-send: the option close-tab or close-window ({v(option)}), a conflict run's excluded or"
              " catch-up,escape")
        grade(any(line.split(" ", 1)[-1] == f"click {hook}" for line in lines), f"ai.log: click {v(hook)}")
        if card_run and hook == "resolve-all":
            grade(any(re.match(rf"\d+ {re.escape(str(option))} resolve-all started \d+ of \d+$", line) for line in lines),
                  f"ai.log: {v(option)} resolve-all started <n> of <m>")
        elif card_run and hook != "explain-conflict":
            log_name = {**CARD_LOG_NAMES, "resolve": "resolution"}.get(hook, "?")
            grade(any(re.match(rf"\d+ {re.escape(str(option))} {re.escape(log_name)} phase preparing$", line)
                      for line in lines), f"ai.log: {v(option)} {v(log_name)} phase preparing")
        else:
            grade(any(re.match(rf"\d+ {re.escape(str(option))} chat {re.escape(str(hook))} generating ", line)
                      for line in lines), f"ai.log: {v(option)} chat {v(hook)}")
    grade(answered == 0, f"requests.stubAnswered 0 ({json.dumps(requests.get('stubAnswered'))})")
    sent = [line for line in lines
            if re.match(r"\d+ (?:stub request|stub tool-call|stub finished|stub stopLoading|language |blocks \[)", line)]
    grade(not sent, f"ai.log: no stub request, tool call or answer stream lines ({len(sent)})")

say("check-ai-canary: FAIL" if failed else "check-ai-canary: PASS")
sys.exit(1 if failed else 0)
PY
}

# check-avatars <avatars.json> [--m8]: grades a -HistqAvatarRun stub output (QaAvatarRun in
# windows/src/Histq.App/Debug/QaFlags.cs; M8 task 18.5). --m8 (exit-m8 only): M9 task 13.5's co-author and agent
# checks apply only when the file records one of their fields (an M8 result has none); without it they always apply.
check_avatars() {
  [ $# -ge 1 ] && [ $# -le 2 ] || usage
  [ $# -eq 1 ] || [ "$2" = "--m8" ] || usage
  [ -f "$1" ] || die "no such file: $1"
  { printf '%s\n' "$leak_py"; cat <<'PY'; } | QA_LEAK_PATTERNS="$leak_patterns" python3 -I - "$1" "${2:-}"
import json
import sys

path = sys.argv[1]
m8 = sys.argv[2] == "--m8"
with open(path, "rb") as f:
    raw = decode(f.read())
try:
    probe = json.loads(raw)
except ValueError as error:
    probe = error
leaks = leak_names(raw)
failed = False
MISSING = object()


def v(value):
    """A VM value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def show(value):
    """A value as graded: a boolean, a number or null as JSON, "missing", else only its type (never free text)."""
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return type(value).__name__


def grade(passed, label, /, **fields):
    global failed
    detail = "  ".join(f"{key} {show(value)}" for key, value in fields.items())
    print(f"{'PASS' if passed else 'FAIL'}  {label}" + (f": {detail}" if detail else ""))
    failed |= not passed


def count(value):
    return isinstance(value, int) and not isinstance(value, bool)


if not isinstance(probe, dict):
    print(f"FAIL  {v(path)} is a JSON object: {type(probe).__name__}")
    grade(not leaks, "no leak-grep pattern in the file" + (": " + ", ".join(leaks) if leaks else ""))
    print("check-avatars: FAIL")
    sys.exit(1)

get = lambda key, obj=probe: obj.get(key, MISSING) if isinstance(obj, dict) else MISSING
requests = get("requests")
word = re.compile(r"^[A-Za-z][A-Za-z0-9-]{0,63}$")
# A route key: "GET <image host>/<template> <status>", the template never a hash, an id, a login or a query.
route_key = re.compile(r"^GET (gravatar\.com|www\.gravatar\.com)/avatar/:hash \d{1,3}$"
                       r"|^GET avatars\.githubusercontent\.com/(u/:id|:login) \d{1,3}$")

print(f"INFO  kind: {v(get('kind')) if word.match(str(get('kind'))) else show(get('kind'))}  "
      f"modeAtStart: {v(get('modeAtStart')) if word.match(str(get('modeAtStart'))) else show(get('modeAtStart'))}  "
      f"failedStep: {v(get('failedStep')) if word.match(str(get('failedStep'))) else show(get('failedStep'))}")
steps = get("steps") if isinstance(get("steps"), list) else []
print("INFO  steps: " + (", ".join(
    f"{v(step.get('id')) if word.match(str(step.get('id'))) else '?'} {show(step.get('ms'))} ms"
    for step in steps if isinstance(step, dict)) or "none"))
fetched = get("avatarFetchRoutes")
fetched = fetched if isinstance(fetched, dict) else {}
answered = get("avatarAnsweredRoutes")
answered = answered if isinstance(answered, dict) else {}
if leaks:
    print("INFO  error and routes withheld: the file holds a leak-grep pattern")
else:
    if get("error") not in (MISSING, None):
        error = str(get("error"))
        print(f"INFO  error: {v(error) if '@' not in error and '://' not in error else '<withheld: an email or a URL>'}")
    for name, routes in (("fetched", fetched), ("answered", answered)):
        for route, n in sorted(routes.items()):
            print(f"INFO  {name} {v(route) if route_key.match(str(route)) else '<not a template>'}: {show(n)}")

grade(get("refused") is False, "not refused (a hosting stub flag and -HistqStateDir on)", refused=get("refused"))
grade(get("ok") is True and count(get("exit")) and get("exit") == 0, "ok, exit 0", ok=get("ok"), exit=get("exit"))
grade(get("cacheEmptyAtStart") is True, "the avatar cache started empty (a fresh state folder)",
      cacheEmptyAtStart=get("cacheEmptyAtStart"))
for key, label in (("graphPicture", "a loaded picture drawn in a graph node"),
                   ("detailPicture", "the detail's author avatar shows the picture"),
                   ("multiplePicture", "the multi-selection's image row shows the picture"),
                   ("multipleMissLocal", "the 404 author's row kept its generated avatar"),
                   ("coloredSet", "the colored mode set"),
                   ("coloredGraph", "the graph drew colored avatars"),
                   ("coloredDetail", "the detail's author avatar is colored"),
                   ("coloredMultiple", "every multi-selection row is colored")):
    grade(get(key) is True, label, **{key: get(key)})
grade(count(get("imagesArrived")) and get("imagesArrived") >= 1, "pictures arrived (AvatarStore.Changed)",
      imagesArrived=get("imagesArrived"))
ok200 = fetched.get("GET gravatar.com/avatar/:hash 200", 0)
ok404 = fetched.get("GET gravatar.com/avatar/:hash 404", 0)
grade(count(ok200) and ok200 >= 1 and count(ok404) and ok404 >= 1,
      "Gravatar fetched with a picture (200) and a miss (404)", fetch200=ok200, fetch404=ok404)
keys = list(fetched) + list(answered)
grade(len(fetched) > 0 and all(route_key.match(str(key)) for key in keys)
      and all(count(n) and n > 0 for n in list(fetched.values()) + list(answered.values())),
      "every avatar route a template on the stub's image hosts, with a count",
      routes=len(keys), notTemplates=sum(1 for key in keys if not route_key.match(str(key))))
fetches, served = get("avatarFetches"), get("avatarAnswered")
grade(count(fetches) and count(served) and fetches == served and fetches >= 2
      and sum(fetched.values()) == fetches and sum(answered.values()) == served,
      "every avatar request answered by the stub (fetches = answered, the routes add up)",
      avatarFetches=fetches, avatarAnswered=served)
zero = ("nonStub", "refused", "bypassed", "foreignToken")
grade(isinstance(requests, dict) and all(count(get(key, requests)) and get(key, requests) == 0 for key in zero),
      "no request outside the stub, refused, bypassed or with a foreign token",
      **{key: get(key, requests) for key in zero})
# The co-authors and the coding agents' logos (M9 task 13.5, on the avatars fixture): exact rows; any agent drawn as the
# plain disc (agent-missing, or detailAgentLogo / multipleAgentLogo false) fails. Always graded, but with --m8 (exit-m8
# re-grading an M8 result, which records none of these fields): then graded when any of them is recorded, all required.
AGENT_FIELDS = ("coAuthors", "coAuthorsMore", "detailAgent", "detailAgentLogo", "agentLogos", "multipleAgent",
                "multipleAgentLogo")
agents = not m8 or any(key in probe for key in AGENT_FIELDS)
if not agents:
    print("INFO  graded as M8 (--m8): no co-author or agent field recorded, M9 task 13.5's agent checks not run")
elif m8:
    print("INFO  graded with --m8: a co-author or agent field recorded, so M9 task 13.5's agent checks run")
co_authors, co_more, logos = get("coAuthors"), get("coAuthorsMore"), get("agentLogos")
row_word = re.compile(r"^(agent|agent-missing):[a-z]{1,20}$|^more:\d{1,4}$|^[a-z]{1,20}$")
if agents:
    for name, rows in (("coAuthors", co_authors), ("coAuthorsMore", co_more), ("agentLogos", logos)):
        print(f"INFO  {name}: " + (", ".join(v(row) if isinstance(row, str) and row_word.match(row) else "<not a row>"
                                             for row in rows) or "none" if isinstance(rows, list) else show(rows)))
    missing = [row for rows in (co_authors, co_more, logos) if isinstance(rows, list)
               for row in rows if isinstance(row, str) and row.startswith("agent-missing:")]
    grade(co_authors == ["agent:claude"], "co-authors: the Claude commit shows one row, with Claude's logo",
          rows=len(co_authors) if isinstance(co_authors, list) else co_authors, claudeLogo=isinstance(co_authors, list)
          and "agent:claude" in co_authors)
    grade(co_more == ["agent:claude", "colored", "more:2"],
          "co-authors: four co-authors show two rows (Claude's logo, a colored avatar), then \"more:2\"",
          rows=len(co_more) if isinstance(co_more, list) else co_more,
          more2=isinstance(co_more, list) and "more:2" in co_more)
    grade(get("detailAgent") is True and get("detailAgentLogo") is True,
          "the Copilot-authored commit's detail author avatar is the agent's logo (not the plain disc)",
          detailAgent=get("detailAgent"), detailAgentLogo=get("detailAgentLogo"))
    grade(isinstance(logos, list) and "agent:copilot" in logos, "the graph drew Copilot's logo for its commit",
          agentLogos=len(logos) if isinstance(logos, list) else logos,
          copilot=isinstance(logos, list) and "agent:copilot" in logos)
    grade(get("multipleAgent") is True and get("multipleAgentLogo") is True,
          "a multi-selection row shows the agent's logo (not the plain disc)",
          multipleAgent=get("multipleAgent"), multipleAgentLogo=get("multipleAgentLogo"))
    grade(not missing and all(isinstance(rows, list) for rows in (co_authors, co_more, logos)),
          "no agent drawn as the plain disc (agent-missing)", agentMissing=len(missing))
grade("@" not in raw and "://" not in raw, "no email and no URL in the file",
      at=raw.count("@"), urls=raw.count("://"))
grade(not leaks, "no leak-grep pattern in the file" + (": " + ", ".join(leaks) if leaks else ""))
print("check-avatars: FAIL" if failed else "check-avatars: PASS")
sys.exit(1 if failed else 0)
PY
}

# check-pr <pr.json> [--merged]: grades a -HistqPrRun output (QaPrRun in windows/src/Histq.App/Debug/QaFlags.cs) by its
# mode; --merged: as GitHub's merged variant (M9 task 13.5), which a file never picks itself (a GitHub merged file
# without it FAILs).
check_pr() {
  [ $# -ge 1 ] && [ $# -le 2 ] || usage
  [ $# -eq 1 ] || [ "$2" = "--merged" ] || usage
  [ -f "$1" ] || die "no such file: $1"
  { printf '%s\n' "$leak_py"; cat <<'PY'; } | QA_LEAK_PATTERNS="$leak_patterns" python3 -I - "$1" "${2:-}"
import json
import sys

path = sys.argv[1]
merged_asked = sys.argv[2] == "--merged"
with open(path, "rb") as f:
    raw = decode(f.read())
try:
    probe = json.loads(raw)
except ValueError as error:
    probe = error
leaks = leak_names(raw)
failed = False
MISSING = object()
CONTENT_LIMIT_MS = 1372
STUB_REREADS = (("reply", 3), ("resolve", 4), ("react", 2))
# GitLab's stub run (M8 task 12.3), derived from the Core page's GitLab call set at -HistqGitHubStubDelay 300: the open
# reads 17 routes once each (PROpenRequestTests' GitLab routes, the discussions in one page; the Mac's total 19 reads
# them in 3 pages of 2), and a reply and a resolve re-read the merge request, the discussions and their GraphQL note
# states (3 / 3: the 76522de client shares the merge request's read; the older 4 / 5 predates it), a general comment's
# award the discussions and their note states (2).
GITLAB_PER_OPEN = 17
GITLAB_REREADS = (("reply", 3), ("resolve", 3), ("react", 2))
GITLAB_WRITES = ("approve", "unapprove", "award", "startThread", "merge")
# Bitbucket's stub runs (M8 task 14.3), derived from the Core clients and page driven through the stub at
# -HistqGitHubStubDelay 300 (a console harness, as for GitLab): Cloud opens #1 in 14 requests, Data Center in 10 (the
# plan's figures; without the delay 16 / 11, the shared reads not joined); a reply re-reads the threads (1), a resolve
# also the pull request and its merge checks (Cloud 3; Data Center 4 with the settings), as PROpenRequestTests'
# Bitbucket rows (the plan's older 2 / 5 predates the shared thread reads). Data Center also reopens.
BITBUCKET_WRITES = ("approve", "requestChanges", "taskCreate", "taskResolve", "taskDelete", "decline", "merge")
BITBUCKET = {
    "bitbucket": {"host": "api.bitbucket.org", "per_open": 14, "rereads": (("reply", 1), ("resolve", 3)),
                  "writes": BITBUCKET_WRITES},
    "bbdc": {"host": "bitbucket.example.com", "per_open": 10, "rereads": (("reply", 1), ("resolve", 4)),
             "writes": BITBUCKET_WRITES + ("reopen",)},
}
BITBUCKET_TABS = ("files", "commits", "conversation")
# Azure DevOps's stub run (M8 task 16.3), derived from the Core client, HostingStore and page driven through the stub at
# -HistqGitHubStubDelay 300 (a console harness, as for GitLab and Bitbucket): the open reads 9 (the pull request, its
# commits, threads and statuses, the head's statuses, the merge strategy policies and the profile once each, the policy
# evaluations twice; the files come from the local diff, no request; without the delay the pull request's shared read is
# not joined: 11, the plan's figure); a reply re-reads the threads (1), a resolve also the pull request, the policies and
# the evaluations (4; PROpenRequestTests' Azure row), a like the threads (1). The plan's reply 2 / resolve 6 predates the
# shared reads. Its tabs are Bitbucket's (Overview, Files, Commits).
AZURE_PER_OPEN = 9
AZURE_REREADS = (("reply", 1), ("resolve", 4), ("react", 1))
AZURE_WRITES = ("approve", "wait", "abandon", "reactivate", "merge")
AZURE_HOSTS = {"dev.azure.com", "app.vssps.visualstudio.com"}
# The review extras (M8 task 17.3), QaPrRun's ExtrasNames, ExtrasWrites and ExtrasExpected: each host's stub run grades
# its expected steps, every other one skipped with a reason word; the seeded variant (-HistqStubPageSeed YES, GitHub and
# GitLab) only the steps that need the seed's data.
EXTRAS_NAMES = ("editDescription", "quote", "pendingStart", "pendingEdit", "pendingDelete", "pendingDiscard", "hide",
                "unhide", "applyOnHost", "applySuggestion")
EXTRAS_WRITES = ("editDescription", "pendingStart", "pendingEdit", "pendingDelete", "pendingDiscard", "hide", "unhide",
                 "applySuggestion")
EXTRAS_EXPECTED = {
    ("github", False): ("editDescription", "quote", "pendingStart", "pendingEdit", "pendingDelete", "pendingDiscard"),
    ("github", True): ("hide", "unhide", "applyOnHost"),
    ("gitlab", False): ("editDescription", "quote", "pendingStart", "pendingEdit", "pendingDiscard"),
    ("gitlab", True): ("applySuggestion",),
}
EXTRAS_DEFAULT = ("editDescription", "quote")
EXTRAS_SKIP_WORDS = {"notOffered", "pageSeed", "needsPageSeed", "coveredByDiscard"}
PAGE_TABS = ("commits", "checks", "files", "conversation")
PAGE_WRITES = ("inline", "review", "assignees", "reviewers", "labels", "close", "reopen", "merge")
PHASE10_WRITES = ("issueComment", "createPr")
REAL_HOSTS = {"api.github.com", "github.com"}
CLEANUP_WORDS = {"ok", "failed", "notFound", "ambiguous", "pending", "notNeeded"}


def v(value):
    """A VM value as printed: control characters blanked, at most 300 characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def show(value):
    """A value as graded: a boolean, a number or null as JSON, "missing", else only its type (never free text)."""
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return type(value).__name__


def grade(passed, label, /, **fields):
    global failed
    detail = "  ".join(f"{key} {show(value)}" for key, value in fields.items())
    print(f"{'PASS' if passed else 'FAIL'}  {label}" + (f": {detail}" if detail else ""))
    failed |= not passed


def count(value):
    return isinstance(value, int) and not isinstance(value, bool)


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool)


if not isinstance(probe, dict):
    print(f"FAIL  {v(path)} is a JSON object: {type(probe).__name__}")
    grade(not leaks, "no leak-grep pattern in the file" + (": " + ", ".join(leaks) if leaks else ""))
    print("check-pr: FAIL")
    sys.exit(1)

get = lambda key, obj=probe: obj.get(key, MISSING) if isinstance(obj, dict) else MISSING
mode = get("mode")
gitlab = mode == "stub" and get("host") == "gitlab"
bitbucket = BITBUCKET.get(get("host")) if mode == "stub" and isinstance(get("host"), str) else None
azure = mode == "stub" and get("host") == "azure"
seeded = mode == "stub" and get("stubPageSeed") is True and get("host") in ("github", "gitlab")
# GitHub's merged variant (M9 task 13.5): -HistqPRMergeable merged on GitHub's stub, without the page seed. The caller
# picks it (--merged), never the file: with --merged its checks run whatever the file says (and a file that is not the
# variant FAILs), without it GitHub's merged file FAILs (exit-m8's github-pr row would pass it without the merged
# steps).
merged_file = mode == "stub" and get("stubMerged") is True and get("host") == "github" \
    and get("stubPageSeed") is not True
merged = merged_asked
seeded = seeded and not merged
timing = get("timing")
requests = get("requests")
actions = get("actions", requests)
cleanups = get("cleanup", requests)
word = re.compile(r"^[A-Za-z][A-Za-z0-9-]{0,63}$")

# INFO first; free text (the error, routes) only when the file holds no leak.
print(f"INFO  mode: {v(mode) if word.match(str(mode)) else show(mode)}  number: {show(get('number'))}  "
      f"failedStep: {v(get('failedStep')) if word.match(str(get('failedStep'))) else show(get('failedStep'))}  "
      f"stubDelayMs: {show(get('stubDelayMs'))}  stubPartDelays: {show(get('stubPartDelays'))}")
print("INFO  timing: " + "  ".join(f"{key} {show(get(key, timing))}" for key in
                                   ("placeholderAtClick", "contentAtClick", "placeholderFrames", "placeholderMs",
                                    "contentFrames", "contentMs", "settledMs")))
print("INFO  requests: " + "  ".join(f"{key} {show(get(key, requests))}" for key in
                                     ("perOpen", "atFirstContent", "replyLookup", "probe", "observed", "answered",
                                      "notFound", "refused", "bypassed", "nonStub", "foreignToken")))
print("INFO  webView: " + "  ".join(f"{key} {show(get(key, get('webView')))}" for key in
                                    ("pages", "requestsSeen", "documentsServed", "requestsDenied", "linksHandedOff")))
for group in (actions, cleanups):
    for name, phase in sorted(group.items()) if isinstance(group, dict) else []:
        label = v(name) if word.match(str(name)) else "?"
        print(f"INFO  {label}: " + "  ".join(f"{key} {show(get(key, phase))}" for key in
                                             ("ok", "wrote", "total", "writeStatus", "rereads", "ms")))
steps = get("pageSteps")
for tab in get("tabs", steps) if isinstance(get("tabs", steps), list) else []:
    name = get("tab", tab)
    print(f"INFO  tab {v(name) if word.match(str(name)) else show(name)}: " + "  ".join(
        f"{key} {show(get(key, tab))}" for key in ("atClick", "ms", "partLoaded", "requests")))
for key in ("inline", "merge"):
    part = get(key, steps)
    if isinstance(part, dict):
        print(f"INFO  {key}: " + "  ".join(f"{name} {show(value)}" for name, value in sorted(part.items())))
if gitlab:
    print(f"INFO  host: gitlab")
    part = get("gitLab")
    if isinstance(part, dict):
        print("INFO  gitLab: " + "  ".join(f"{name} {show(value)}" for name, value in sorted(part.items())))
if bitbucket:
    print(f"INFO  host: {get('host')}")
    part = get("bitbucket")
    if isinstance(part, dict):
        print("INFO  bitbucket: " + "  ".join(f"{name} {show(value)}" for name, value in sorted(part.items())))
if azure:
    print("INFO  host: azure")
    part = get("azure")
    if isinstance(part, dict):
        print("INFO  azure: " + "  ".join(f"{name} {show(value)}" for name, value in sorted(part.items())))
if merged:
    part = get("mergedPr")
    if isinstance(part, dict):
        print("INFO  mergedPr: " + "  ".join(
            f"{name} {v(value) if name == 'deleteChoice' and value in ('host', 'hostAndLocal') else show(value)}"
            for name, value in sorted(part.items())))
extras = get("reviewExtras")
if isinstance(extras, dict):
    print(f"INFO  reviewExtras: pageSeed {show(get('pageSeed', extras))}")
    for name, step in sorted(get("steps", extras).items()) if isinstance(get("steps", extras), dict) else []:
        print(f"INFO  reviewExtras {v(name) if word.match(str(name)) else '?'}: " + ("  ".join(
            f"{key} {show(value)}" for key, value in sorted(step.items())) if isinstance(step, dict) else show(step)))
    for name, reason in sorted(get("skipped", extras).items()) if isinstance(get("skipped", extras), dict) else []:
        print(f"INFO  reviewExtras skipped {v(name) if word.match(str(name)) else '?'}: "
              f"{v(reason) if isinstance(reason, str) and reason in EXTRAS_SKIP_WORDS else show(reason)}")
phase10 = get("phase10")
for key in ("issue", "createPr", "chip", "refresh"):
    part = get(key, phase10)
    if isinstance(part, dict):
        print(f"INFO  phase10 {key}: " + "  ".join(f"{name} {show(value)}" for name, value in sorted(part.items())
                                                  if not isinstance(value, (list, dict))))
if leaks:
    print("INFO  error and routes withheld: the file holds a leak-grep pattern")
else:
    if get("error") not in (MISSING, None):
        print(f"INFO  error: {v(get('error'))}")
    for route in get("openRoutes", requests) if isinstance(get("openRoutes", requests), list) else []:
        print(f"INFO  open {v(route)}")
    for group in (actions, cleanups):
        for name, phase in sorted(group.items()) if isinstance(group, dict) else []:
            for route in get("routes", phase) if isinstance(get("routes", phase), list) else []:
                print(f"INFO  {v(name)} {v(route)}")
    hosts = get("hosts", requests)
    for host, n in sorted(hosts.items()) if isinstance(hosts, dict) else []:
        print(f"INFO  host {v(host)}: {show(n)}")
    for key in ("originKind",):
        if get(key, steps) not in (MISSING, None):
            print(f"INFO  pageSteps {key}: {v(get(key, steps))}")
    not_run = get("notRun", steps)
    for name, reason in sorted(not_run.items()) if isinstance(not_run, dict) else []:
        print(f"INFO  not run {v(name)}: {v(reason)}")
    merge_part = get("merge", steps)
    if get("methodShown", merge_part) not in (MISSING, None):
        print(f"INFO  merge method shown: {v(get('methodShown', merge_part))}")
    for key, field in (("issue", "routes"), ("createPr", "openRoutes"), ("refresh", "routes")):
        routes = get(field, get(key, phase10))
        for route in routes if isinstance(routes, list) else []:
            print(f"INFO  phase10 {key} {v(route)}")

grade(mode in ("stub", "real"), "mode is stub or real", mode=mode if mode is MISSING else (mode in ("stub", "real")))
grade(get("refused") is False, "not refused", refused=get("refused"))
grade(get("ok") is True and count(get("exit")) and get("exit") == 0, "ok, exit 0", ok=get("ok"), exit=get("exit"))
grade(get("placeholderAtClick", timing) is True, "the detail's placeholder shows in the click's own call (frame 1)",
      placeholderAtClick=get("placeholderAtClick", timing))
grade(number(get("contentMs", timing)), "the Conversation showed (contentMs)", contentMs=get("contentMs", timing))


def action(name, low, high):
    phase = get(name, actions)
    rereads, status = get("rereads", phase), get("writeStatus", phase)
    grade(get("ok", phase) is True and count(status) and 200 <= status < 300 and count(rereads) and low <= rereads <= high,
          f"{name}: written (2xx) and {low if low == high else f'{low}-{high}'} re-read requests after the write",
          ok=get("ok", phase), writeStatus=status, rereads=rereads)


def review_extras(host, seeded_run):
    """The review extras (M8 task 17.3): the host's expected steps ran, the others skipped with a reason word."""
    part = get("reviewExtras")
    ran, skipped = get("steps", part), get("skipped", part)
    expected = EXTRAS_EXPECTED.get((host, seeded_run), EXTRAS_DEFAULT)
    grade(get("pageSeed", part) is seeded_run, "review extras: recorded for this run's page seed",
          pageSeed=get("pageSeed", part))
    for name in expected:
        step = get(name, ran)
        if name in EXTRAS_WRITES:
            phase = get(name, actions)
            status = get("writeStatus", phase)
            fields = {"ok": get("ok", phase), "writeStatus": status, "atOnce": get("atOnce", step),
                      "kept": get("kept", step)}
            if name == "pendingStart":
                fields["composerAtClick"] = get("composerAtClick", step)
            if name == "applySuggestion":
                for key in ("busyAtClick", "appliedShown", "shownBeforeAnswer", "buttonGoneAtShown", "buttonGone",
                            "menuShown"):
                    fields[key] = get(key, step)
            passed = (fields.pop("ok") is True and count(status) and 200 <= status < 300
                      and all(value is True for key, value in fields.items() if key != "writeStatus"))
            menu = get("menuOffersApply", step)
            if name == "applySuggestion":
                # The write is the suggestion's own apply (its id templated), not the batch's.
                route = get("writeRoute", phase)
                applies = isinstance(route, str) and route.startswith("PUT /api/v4/suggestions/:x/apply ")
                passed = passed and menu is False and applies
                fields["menuOffersApply"] = menu
                fields["applyRoute"] = applies
            grade(passed, f"review extras {name}: written (2xx), shown before the host answered, read back after",
                  ok=get("ok", phase), **fields, ms=get("ms", phase))
        elif name == "quote":
            n = get("requests", step)
            grade(get("draftQuoted", step) is True and get("focusKeySet", step) is True and count(n) and n == 0,
                  "review extras quote: the box's draft quoted and its focus key set in the call, no request",
                  draftQuoted=get("draftQuoted", step), focusKeySet=get("focusKeySet", step),
                  focusTaken=get("focusTaken", step), requests=n)
        else:
            n = get("requests", step)
            grade(all(get(key, step) is True for key in ("recorded", "https", "onHost")) and count(n) and n == 0,
                  f"review extras {name}: one https link on the pull request's host recorded, no browser, no request",
                  recorded=get("recorded", step), https=get("https", step), onHost=get("onHost", step), requests=n)
    others = [name for name in EXTRAS_NAMES if name not in expected]
    grade(isinstance(ran, dict) and isinstance(skipped, dict)
          and all(name in skipped and name not in ran and isinstance(skipped[name], str) and skipped[name] in EXTRAS_SKIP_WORDS for name in others)
          and not any(name in skipped for name in expected),
          "review extras: every other step skipped with its reason",
          skipped=len(skipped) if isinstance(skipped, dict) else skipped, others=len(others))


if merged:
    grade(merged_file,
          "--merged: the file is GitHub's merged variant (stub mode, host github, stubMerged true, no page seed)",
          stubMerged=get("stubMerged"), github=get("host") == "github", stub=mode == "stub",
          stubPageSeed=get("stubPageSeed"))
elif merged_file:
    grade(False, "stubMerged true: GitHub's merged variant is graded only with --merged", stubMerged=get("stubMerged"))
if seeded:
    # The seeded variant (M8 task 17.3, -HistqStubPageSeed YES on GitHub's or GitLab's stub): the open, then the seed's
    # review extras only; no open count, re-read or merge check.
    host = get("host")
    grade(get("stubDelayMs") == 300 and get("stubPartDelays") is False,
          "the stub's answers wait 300 ms (-HistqGitHubStubDelay 300, no part delays: atOnce needs the wait)",
          stubDelayMs=get("stubDelayMs"), stubPartDelays=get("stubPartDelays"))
    grade(isinstance(requests, dict) and count(get("answered", requests)) and get("answered", requests) > 0,
          "the stub answered", answered=get("answered", requests))
    # avatarFetches (M8 task 18.5): the stub answers the image hosts, so a wrong avatar load would not be refused.
    zero = ("nonStub", "bypassed", "refused", "foreignToken", "avatarFetches")
    grade(isinstance(requests, dict) and all(count(get(key, requests)) and get(key, requests) == 0 for key in zero),
          "no request outside the stub, bypassed, refused or with a foreign token, and no avatar fetch (drawn on a stub)",
          **{key: get(key, requests) for key in zero})
    if host == "gitlab":
        hosts = get("hosts", requests)
        others = sorted(set(hosts) - {"gitlab.com"}) if isinstance(hosts, dict) else []
        grade(isinstance(hosts, dict) and len(hosts) > 0 and not others, "every hosting request went to gitlab.com",
              hosts=hosts if hosts is MISSING else len(hosts) if isinstance(hosts, dict) else hosts, others=len(others))
    origin = get("originKind", steps)
    grade(origin in ("local", "none"), "the repo's origin is a local path or none",
          originLocal=origin if origin is MISSING else origin in ("local", "none"))
    review_extras(host, True)
    not_run = get("notRun", steps)
    grade(isinstance(not_run, dict) and not not_run, "every review extra ran (pageSteps.notRun empty)",
          notRun=not_run if not_run is MISSING else len(not_run) if isinstance(not_run, dict) else not_run)
elif merged:
    # GitHub's merged variant (M9 task 13.5, -HistqPRMergeable merged on GitHub's stub): the open, then the merged box's
    # Delete branch on the host and Revert; no open count, re-read, page step or merge check.
    grade(isinstance(requests, dict) and count(get("answered", requests)) and get("answered", requests) > 0,
          "the stub answered", answered=get("answered", requests))
    # avatarFetches (M8 task 18.5): the stub answers the image hosts, so a wrong avatar load would not be refused.
    zero = ("nonStub", "bypassed", "refused", "foreignToken", "avatarFetches")
    grade(isinstance(requests, dict) and all(count(get(key, requests)) and get(key, requests) == 0 for key in zero),
          "no request outside the stub, bypassed, refused or with a foreign token, and no avatar fetch (drawn on a stub)",
          **{key: get(key, requests) for key in zero})
    origin = get("originKind", steps)
    grade(origin in ("local", "none"), "the repo's origin is a local path or none (the delete's prune stays local)",
          originLocal=origin if origin is MISSING else origin in ("local", "none"))
    part = get("mergedPr")
    grade(get("mergedShown", part) is True and get("localBranch", part) is False and get("hostAndLocalOff", part) is True,
          "merged box: #1 merged with its head branch; no local branch, so \"Delete on GitHub and Locally\" is off",
          mergedShown=get("mergedShown", part), localBranch=get("localBranch", part),
          hostAndLocalOff=get("hostAndLocalOff", part))
    phase = get("deleteHost", actions)
    status, route = get("writeStatus", phase), get("writeRoute", phase)
    routed = isinstance(route, str) and re.match(r"^DELETE /repos/:x/:x/git/refs/heads/:x 2\d\d$", route) is not None
    grade(get("ok", phase) is True and count(status) and 200 <= status < 300 and routed,
          "deleteHost: the head branch deleted on the host (DELETE git/refs/heads, 2xx)",
          ok=get("ok", phase), writeStatus=status, deleteRoute=routed, ms=get("ms", phase))
    choice = get("deleteChoice", part)
    grade(choice == "host" and get("hostDeleteDone", part) is True and get("branchGoneShown", part) is True,
          "deleteHost: \"Delete on GitHub\" confirmed, the delete went through, the re-read shows the branch gone",
          choiceHost=choice if choice is MISSING else choice == "host", hostDeleteDone=get("hostDeleteDone", part),
          branchGoneShown=get("branchGoneShown", part))
    phase = get("revert", actions)
    routes = get("routes", phase)
    graphql = sum(1 for route in routes if isinstance(route, str) and re.match(r"^POST /graphql 2\d\d$", route)) \
        if isinstance(routes, list) else 0
    grade(get("ok", phase) is True and graphql >= 2,
          "revert: written through GraphQL (#1's node id, then the revert mutation), 2xx",
          ok=get("ok", phase), graphql=graphql, ms=get("ms", phase))
    started, created = get("revertStarted", part), get("revertCreated", part)
    grade(count(started) and started == 1 and count(created) and created == 3 and get("revertOpenedInPanel", part) is True,
          "revert: #1's revert opened the stub's #3, shown in panel 2",
          revertStarted=started, revertCreated=created, revertOpenedInPanel=get("revertOpenedInPanel", part))
    not_run = get("notRun", steps)
    grade(isinstance(not_run, dict) and not not_run, "every merged step ran (pageSteps.notRun empty)",
          notRun=not_run if not_run is MISSING else len(not_run) if isinstance(not_run, dict) else not_run)
elif gitlab:
    # GitLab's stub run (M8 task 12.3): the derived counts; no first-content gate (1372 ms is GitHub's), recorded only.
    grade(get("stubDelayMs") == 300 and get("stubPartDelays") is False,
          "the stub's answers wait 300 ms (-HistqGitHubStubDelay 300, no part delays)",
          stubDelayMs=get("stubDelayMs"), stubPartDelays=get("stubPartDelays"))
    per_open = get("perOpen", requests)
    grade(count(per_open) and per_open == GITLAB_PER_OPEN,
          f"{GITLAB_PER_OPEN} requests per open of !1 (row click until settled, lists left out)", perOpen=per_open,
          atFirstContent=get("atFirstContent", requests))
    for name, n in GITLAB_REREADS:
        action(name, n, n)
    grade(isinstance(requests, dict) and count(get("answered", requests)) and get("answered", requests) > 0,
          "the stub answered", answered=get("answered", requests))
    # avatarFetches (M8 task 18.5): the stub answers the image hosts, so a wrong avatar load would not be refused.
    zero = ("nonStub", "bypassed", "refused", "foreignToken", "avatarFetches")
    grade(isinstance(requests, dict) and all(count(get(key, requests)) and get(key, requests) == 0 for key in zero),
          "no request outside the stub, bypassed, refused or with a foreign token, and no avatar fetch (drawn on a stub)",
          **{key: get(key, requests) for key in zero})
    hosts = get("hosts", requests)
    others = sorted(set(hosts) - {"gitlab.com"}) if isinstance(hosts, dict) else []
    grade(isinstance(hosts, dict) and len(hosts) > 0 and not others, "every hosting request went to gitlab.com",
          hosts=hosts if hosts is MISSING else len(hosts) if isinstance(hosts, dict) else hosts, others=len(others))
    origin = get("originKind", steps)
    grade(origin in ("local", "none"), "the repo's origin is a local path or none (the merge's prune stays local)",
          originLocal=origin if origin is MISSING else origin in ("local", "none"))
    tabs = get("tabs", steps)
    by_tab = {get("tab", tab): tab for tab in tabs if isinstance(tab, dict)} if isinstance(tabs, list) else {}
    for name in PAGE_TABS:
        tab = by_tab.get(name, MISSING)
        grade(get("atClick", tab) is True, f"tab {name}: shows in the click's own call (frame 1)",
              atClick=get("atClick", tab), ms=get("ms", tab))
    for name in GITLAB_WRITES:
        phase = get(name, actions)
        status = get("writeStatus", phase)
        grade(get("ok", phase) is True and count(status) and 200 <= status < 300, f"{name}: written (2xx)",
              ok=get("ok", phase), writeStatus=status, rereads=get("rereads", phase), ms=get("ms", phase))
    part = get("gitLab")
    grade(get("approveOffered", part) is True, "approve: the approval box offered Approve",
          approveOffered=get("approveOffered", part))
    grade(get("awardKept", part) is True, "award: the award bar's emoji reads toggled after the re-read",
          awardKept=get("awardKept", part), awardAdded=get("awardAdded", part))
    grade(get("threadKept", part) is True, "Start thread: the new thread shows after the re-read",
          threadKept=get("threadKept", part))
    sort_requests = get("sortRequests", part)
    grade(get("sortPressed", part) is True and get("sortAtClick", part) is True and get("sortRestored", part) is True
          and count(sort_requests) and sort_requests == 0,
          "Activity sort: the new order in the click's own call, put back after, no request",
          sortPressed=get("sortPressed", part), sortAtClick=get("sortAtClick", part),
          sortRestored=get("sortRestored", part), sortRequests=sort_requests)
    merge = get("merge", steps)
    method = get("methodShown", merge)
    grade(get("started", merge) is True and get("mergedBoxShown", merge) is True and method == "squash",
          "merge: Squash commits ticked, Merge clicked (confirmation by the QA hook), the merged box shown",
          started=get("started", merge), mergedBoxShown=get("mergedBoxShown", merge),
          methodSquash=method if method is MISSING else method == "squash")
    review_extras("gitlab", False)
    not_run = get("notRun", steps)
    grade(isinstance(not_run, dict) and not not_run, "every page step ran (pageSteps.notRun empty)",
          notRun=not_run if not_run is MISSING else len(not_run) if isinstance(not_run, dict) else not_run)
elif bitbucket:
    # Bitbucket's stub runs (M8 task 14.3): the derived counts; no first-content gate (1372 ms is GitHub's), recorded only.
    grade(get("stubDelayMs") == 300 and get("stubPartDelays") is False,
          "the stub's answers wait 300 ms (-HistqGitHubStubDelay 300, no part delays)",
          stubDelayMs=get("stubDelayMs"), stubPartDelays=get("stubPartDelays"))
    per_open = get("perOpen", requests)
    grade(count(per_open) and per_open == bitbucket["per_open"],
          f"{bitbucket['per_open']} requests per open of #1 (row click until settled, lists left out)", perOpen=per_open,
          atFirstContent=get("atFirstContent", requests))
    for name, n in bitbucket["rereads"]:
        action(name, n, n)
    grade(isinstance(requests, dict) and count(get("answered", requests)) and get("answered", requests) > 0,
          "the stub answered", answered=get("answered", requests))
    # avatarFetches (M8 task 18.5): the stub answers the image hosts, so a wrong avatar load would not be refused.
    zero = ("nonStub", "bypassed", "refused", "foreignToken", "avatarFetches")
    grade(isinstance(requests, dict) and all(count(get(key, requests)) and get(key, requests) == 0 for key in zero),
          "no request outside the stub, bypassed, refused or with a foreign token, and no avatar fetch (drawn on a stub)",
          **{key: get(key, requests) for key in zero})
    hosts = get("hosts", requests)
    others = sorted(set(hosts) - {bitbucket["host"]}) if isinstance(hosts, dict) else []
    grade(isinstance(hosts, dict) and len(hosts) > 0 and not others, f"every hosting request went to {bitbucket['host']}",
          hosts=hosts if hosts is MISSING else len(hosts) if isinstance(hosts, dict) else hosts, others=len(others))
    origin = get("originKind", steps)
    grade(origin in ("local", "none"), "the repo's origin is a local path or none (the merge's prune stays local)",
          originLocal=origin if origin is MISSING else origin in ("local", "none"))
    tabs = get("tabs", steps)
    by_tab = {get("tab", tab): tab for tab in tabs if isinstance(tab, dict)} if isinstance(tabs, list) else {}
    for name in BITBUCKET_TABS:
        tab = by_tab.get(name, MISSING)
        grade(get("atClick", tab) is True, f"tab {name}: shows in the click's own call (frame 1)",
              atClick=get("atClick", tab), ms=get("ms", tab))
    for name in bitbucket["writes"]:
        phase = get(name, actions)
        status = get("writeStatus", phase)
        grade(get("ok", phase) is True and count(status) and 200 <= status < 300, f"{name}: written (2xx)",
              ok=get("ok", phase), writeStatus=status, rereads=get("rereads", phase), ms=get("ms", phase))
    part = get("bitbucket")
    grade(get("approveOffered", part) is True, "approve: the header offered Approve",
          approveOffered=get("approveOffered", part))
    grade(all(get(key, part) is True for key in ("taskKept", "taskResolvedKept", "taskDeletedGone")),
          "tasks: the new task shows, then reads resolved, then is gone, each after its re-read",
          taskKept=get("taskKept", part), taskResolvedKept=get("taskResolvedKept", part),
          taskDeletedGone=get("taskDeletedGone", part))
    merge = get("merge", steps)
    method = get("methodShown", merge)
    grade(get("started", merge) is True and get("mergedBoxShown", merge) is True and method == "squash",
          "merge: squash picked, Merge clicked (confirmation by the QA hook), the merged box shown",
          started=get("started", merge), mergedBoxShown=get("mergedBoxShown", merge),
          methodSquash=method if method is MISSING else method == "squash")
    grade(get("closeSourceShown", merge) is True and get("closeSourceSent", merge) is True,
          "merge: Close source branch ticked and the source branch closed with it (as the stub received it)",
          closeSourceShown=get("closeSourceShown", merge), closeSourceSent=get("closeSourceSent", merge))
    review_extras(get("host"), False)
    not_run = get("notRun", steps)
    grade(isinstance(not_run, dict) and not not_run, "every page step ran (pageSteps.notRun empty)",
          notRun=not_run if not_run is MISSING else len(not_run) if isinstance(not_run, dict) else not_run)
elif azure:
    # Azure DevOps's stub run (M8 task 16.3): the derived counts; no first-content gate (1372 ms is GitHub's), recorded.
    grade(get("stubDelayMs") == 300 and get("stubPartDelays") is False,
          "the stub's answers wait 300 ms (-HistqGitHubStubDelay 300, no part delays)",
          stubDelayMs=get("stubDelayMs"), stubPartDelays=get("stubPartDelays"))
    per_open = get("perOpen", requests)
    grade(count(per_open) and per_open == AZURE_PER_OPEN,
          f"{AZURE_PER_OPEN} requests per open of #1 (row click until settled, lists left out)", perOpen=per_open,
          atFirstContent=get("atFirstContent", requests))
    for name, n in AZURE_REREADS:
        action(name, n, n)
    grade(isinstance(requests, dict) and count(get("answered", requests)) and get("answered", requests) > 0,
          "the stub answered", answered=get("answered", requests))
    # avatarFetches (M8 task 18.5): the stub answers the image hosts, so a wrong avatar load would not be refused.
    zero = ("nonStub", "bypassed", "refused", "foreignToken", "avatarFetches")
    grade(isinstance(requests, dict) and all(count(get(key, requests)) and get(key, requests) == 0 for key in zero),
          "no request outside the stub, bypassed, refused or with a foreign token, and no avatar fetch (drawn on a stub)",
          **{key: get(key, requests) for key in zero})
    hosts = get("hosts", requests)
    others = sorted(set(hosts) - AZURE_HOSTS) if isinstance(hosts, dict) else []
    grade(isinstance(hosts, dict) and len(hosts) > 0 and not others,
          "every hosting request went to dev.azure.com or app.vssps.visualstudio.com",
          hosts=hosts if hosts is MISSING else len(hosts) if isinstance(hosts, dict) else hosts, others=len(others))
    origin = get("originKind", steps)
    grade(origin in ("local", "none"), "the repo's origin is a local path or none (the merge's prune stays local)",
          originLocal=origin if origin is MISSING else origin in ("local", "none"))
    tabs = get("tabs", steps)
    by_tab = {get("tab", tab): tab for tab in tabs if isinstance(tab, dict)} if isinstance(tabs, list) else {}
    for name in BITBUCKET_TABS:
        tab = by_tab.get(name, MISSING)
        grade(get("atClick", tab) is True, f"tab {name}: shows in the click's own call (frame 1)",
              atClick=get("atClick", tab), ms=get("ms", tab))
    for name in AZURE_WRITES:
        phase = get(name, actions)
        status = get("writeStatus", phase)
        grade(get("ok", phase) is True and count(status) and 200 <= status < 300, f"{name}: written (2xx)",
              ok=get("ok", phase), writeStatus=status, rereads=get("rereads", phase), ms=get("ms", phase))
    part = get("azure")
    grade(get("likeKept", part) is True, "like: taken back and read so after the re-read (the stub keeps it)",
          likeKept=get("likeKept", part))
    files = get("localFiles", part)
    grade(get("localFilesLoaded", part) is True and count(files) and files >= 3 and get("threadFileListed", part) is True,
          "files: the local diff loaded (real git under the stub) with long.txt listed",
          localFilesLoaded=get("localFilesLoaded", part), localFiles=files, threadFileListed=get("threadFileListed", part))
    placed = get("threadCardsPlaced", part)
    grade(count(placed) and placed >= 2, "files: long.txt's file threads placed under its lines (new 10, old 40)",
          threadCardsPlaced=placed)
    grade(all(get(key, part) is True for key in ("approveOffered", "approveKept", "waitKept")),
          "votes: Approve offered, then approve and wait for author each read back after its re-read",
          approveOffered=get("approveOffered", part), approveKept=get("approveKept", part),
          waitKept=get("waitKept", part))
    merge = get("merge", steps)
    method = get("methodShown", merge)
    sent = get("strategySent", merge)
    grade(get("started", merge) is True and get("mergedBoxShown", merge) is True and method == "squash"
          and sent == "squash",
          "merge: squash picked, Complete clicked (confirmation by the QA hook), the completed box shown, squash sent",
          started=get("started", merge), mergedBoxShown=get("mergedBoxShown", merge),
          methodSquash=method if method is MISSING else method == "squash",
          strategySquash=sent if sent is MISSING else sent == "squash")
    review_extras("azure", False)
    not_run = get("notRun", steps)
    grade(isinstance(not_run, dict) and not not_run, "every page step ran (pageSteps.notRun empty)",
          notRun=not_run if not_run is MISSING else len(not_run) if isinstance(not_run, dict) else not_run)
elif mode == "stub":
    grade(get("stubDelayMs") == 300 and get("stubPartDelays") is False,
          "the stub's answers wait 300 ms (-HistqGitHubStubDelay 300, no part delays)",
          stubDelayMs=get("stubDelayMs"), stubPartDelays=get("stubPartDelays"))
    content = get("contentMs", timing)
    grade(number(content) and content <= CONTENT_LIMIT_MS, f"first content <= {CONTENT_LIMIT_MS} ms at delay 300",
          contentMs=content)
    for name, n in STUB_REREADS:
        action(name, n, n)
    grade(isinstance(requests, dict) and count(get("answered", requests)) and get("answered", requests) > 0,
          "the stub answered", answered=get("answered", requests))
    # avatarFetches (M8 task 18.5): the stub answers the image hosts, so a wrong avatar load would not be refused.
    zero = ("nonStub", "bypassed", "refused", "foreignToken", "avatarFetches")
    grade(isinstance(requests, dict) and all(count(get(key, requests)) and get(key, requests) == 0 for key in zero),
          "no request outside the stub, bypassed, refused or with a foreign token, and no avatar fetch (drawn on a stub)",
          **{key: get(key, requests) for key in zero})
    # The page steps (M8 task 9.5); a missing field FAILs here, in stub mode only.
    origin = get("originKind", steps)
    grade(origin in ("local", "none"), "the repo's origin is a local path or none (the merge's prune stays local)",
          originLocal=origin if origin is MISSING else origin in ("local", "none"))
    tabs = get("tabs", steps)
    by_tab = {get("tab", tab): tab for tab in tabs if isinstance(tab, dict)} if isinstance(tabs, list) else {}
    for name in PAGE_TABS:
        tab = by_tab.get(name, MISSING)
        grade(get("atClick", tab) is True, f"tab {name}: shows in the click's own call (frame 1)",
              atClick=get("atClick", tab), ms=get("ms", tab))
    for name in PAGE_WRITES:
        phase = get(name, actions)
        status = get("writeStatus", phase)
        grade(get("ok", phase) is True and count(status) and 200 <= status < 300, f"{name}: written (2xx)",
              ok=get("ok", phase), writeStatus=status, rereads=get("rereads", phase), ms=get("ms", phase))
    inline = get("inline", steps)
    grade(all(get(key, inline) is True for key in ("composerAtClick", "optimisticThread", "optimisticCard")),
          "inline comment: the box opened under the line at the press, its thread shown before the host answered",
          composerAtClick=get("composerAtClick", inline), optimisticThread=get("optimisticThread", inline),
          optimisticCard=get("optimisticCard", inline))
    merge = get("merge", steps)
    method = get("methodShown", merge)
    grade(get("started", merge) is True and get("mergedBoxShown", merge) is True and method == "squash",
          "merge: squash picked, Merge clicked (confirmation by the QA hook), the merged box shown",
          started=get("started", merge), mergedBoxShown=get("mergedBoxShown", merge),
          methodSquash=method if method is MISSING else method == "squash")
    # The phase-10 steps (M8 task 10.6); a missing field FAILs here, in stub mode only.
    issue = get("issue", phase10)
    grade(get("placeholderAtClick", issue) is True and number(get("contentMs", issue)),
          "issue #2: its row's click shows the issue's placeholder in the click's own call (frame 1), then its content",
          placeholderAtClick=get("placeholderAtClick", issue), contentMs=get("contentMs", issue),
          requests=get("requests", issue))
    create = get("createPr", phase10)
    grade(get("entryEnabled", create) is True and get("templateMarker", create) is True,
          "Create Pull Request: the menu entry enabled, the form's description filled from the template",
          entryEnabled=get("entryEnabled", create), dialogShown=get("dialogShown", create),
          descriptionPrefilled=get("descriptionPrefilled", create), templateMarker=get("templateMarker", create))
    grade(get("openedInPanel", create) is True and count(get("number", create)),
          "Create Pull Request: the created pull request opens in panel 2",
          openedInPanel=get("openedInPanel", create), number=get("number", create), openMs=get("openMs", create))
    chip = get("chip", phase10)
    grade(get("openedAtPress", chip) is True and get("selectionUnchanged", chip) is True and number(get("contentMs", chip)),
          "chip: a press on #1's drawn chip opens it in the press's call, the graph's selection unchanged",
          drawn=get("drawn", chip), cut=get("cut", chip), openedAtPress=get("openedAtPress", chip),
          selectionUnchanged=get("selectionUnchanged", chip), contentMs=get("contentMs", chip))
    refresh = get("refresh", phase10)
    pulls = get("pullsAfterFetch", refresh)
    grade(get("fetchOk", refresh) is True and count(pulls) and pulls > 0,
          "refresh after fetch: Fetch All went through, then the open pull requests were read in its flow",
          fetchOk=get("fetchOk", refresh), pullsAfterFetch=pulls)
    for name in PHASE10_WRITES:
        phase = get(name, actions)
        status = get("writeStatus", phase)
        grade(get("ok", phase) is True and count(status) and 200 <= status < 300, f"{name}: written (2xx)",
              ok=get("ok", phase), writeStatus=status, rereads=get("rereads", phase), ms=get("ms", phase))
    review_extras("github", False)
    not_run = get("notRun", steps)
    grade(isinstance(not_run, dict) and not not_run, "every page step ran (pageSteps.notRun empty)",
          notRun=not_run if not_run is MISSING else len(not_run) if isinstance(not_run, dict) else not_run)
elif mode == "real":
    per_open = get("perOpen", requests)
    grade(count(per_open) and 10 <= per_open <= 17, "10-17 requests per open (row click until settled, lists left out)",
          perOpen=per_open)
    for name in ("reply", "resolve"):
        action(name, 2, 4)
    cleanup = get("cleanup")
    replied, unresolved = get("replyDeleted", cleanup), get("threadUnresolved", cleanup)
    grade(replied == "ok" and unresolved == "ok", "clean-up done: the reply deleted, the thread unresolved",
          replyDeleted=replied if replied is MISSING else replied == "ok",
          threadUnresolved=unresolved if unresolved is MISSING else unresolved == "ok")
    for key, state in (("replyDeleted", replied), ("threadUnresolved", unresolved)):
        if state != "ok":
            print(f"INFO  cleanup {key}: {state if state in CLEANUP_WORDS else show(state)}")
    reply_id, node_id = get("replyId"), get("threadNodeId")
    grade(count(reply_id) and reply_id > 0 and isinstance(node_id, str) and node_id.strip() != "",
          "the reply id and the thread node id recorded",
          replyId=reply_id if reply_id is MISSING else count(reply_id),
          threadNodeId=node_id if node_id is MISSING else isinstance(node_id, str) and node_id.strip() != "")
    hosts = get("hosts", requests)
    others = sorted(set(hosts) - REAL_HOSTS) if isinstance(hosts, dict) else []
    grade(isinstance(hosts, dict) and len(hosts) > 0 and not others,
          "no request to a host other than api.github.com or github.com",
          hosts=hosts if hosts is MISSING else len(hosts) if isinstance(hosts, dict) else hosts, others=len(others))
grade(count(get("browserLaunched")) and get("browserLaunched") == 0, "no browser launched",
      browserLaunched=get("browserLaunched"))
grade(not leaks, "no leak-grep pattern in the file" + (": " + ", ".join(leaks) if leaks else ""))
print("check-pr: FAIL" if failed else "check-pr: PASS")
sys.exit(1 if failed else 0)
PY
}

# persist-profile: the M8 persistent sign-in profile's seed (README "Persistent sign-in"), a PowerShell 5 script whose
# header comments hold the reseed, launch and teardown lines. The profile id is QaFlags.PersistentProfileIdText, read
# from the C# source so the two never drift; the Credential Manager target is CredentialStore's
# Histq/<kind>.<PROFILEID>.<host> with HostingTokens.RawKind's "github" and the id upper case.
persist_profile() {
  [ $# -eq 0 ] || usage
  local source="$repo_root/windows/src/Histq.App/Debug/QaFlags.cs" id target
  [ -f "$source" ] || die "no $source: the persistent profile id is read from QaFlags.PersistentProfileIdText"
  id="$(sed -n 's/.*const string PersistentProfileIdText = "\([^"]*\)";.*/\1/p' "$source")"
  [[ "$id" =~ ^[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}$ ]] ||
    die "QaFlags.PersistentProfileIdText not found once as an upper-case GUID in $source"
  target="Histq/github.$id.github.com"
  local exec='"$VMPAL" --cli exec "WinVM2" --timeout'
  cat <<'HEAD'
# Generated by windows/scripts/qa-data.sh persist-profile: the M8 persistent sign-in profile (plan
# 2026-12-04-windows-m8-hosting-prs, README "Persistent sign-in"), seeded in C:\HistqQA\persist\m8-github: its own state
# folder and the demo repo bound to it. It never touches Credential Manager. Copy and run (ASCII, no BOM):
#   windows/scripts/qa-data.sh persist-profile > ~/Downloads/HistqQA-data/m8-persist.ps1 &&
#     "$VMPAL" --cli cp ~/Downloads/HistqQA-data/m8-persist.ps1 'WinVM2:C:\HistqQA\data'
#   "$VMPAL" --cli exec "WinVM2" --timeout 2m -- powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\HistqQA\data\m8-persist.ps1
# It throws when C:\HistqQA\persist\m8-github exists. Reseed (close Histq first) with -Force: the folder is removed and
# seeded again, the token stays in Credential Manager under the same target, and the new profiles.json has no account
# (sign in again, which overwrites that target, or run the teardown first):
#   "$VMPAL" --cli exec "WinVM2" --timeout 2m -- powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\HistqQA\data\m8-persist.ps1 -Force
# Launch on it (vm-build's output; -AppArgs needs -Wait; a value with spaces goes as '"a b"'):
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\persist\m8-github\state','-HistqOpen','C:\HistqQA\persist\m8-github\demo'
# Teardown (README "Token left in the VM on a stop"; the #oauth record exists only after an OAuth sign-in with a
# refresh token, so its delete may answer "Element not found"), then check that no Histq/ target is left:
HEAD
  printf '#   %s 1m -- cmdkey.exe /delete:%s\n' "$exec" "$target"
  printf '#   %s 1m -- cmdkey.exe /delete:%s#oauth\n' "$exec" "$target"
  printf '#   %s 1m -- powershell.exe -NoProfile -Command Remove-Item -Recurse -Force C:\\HistqQA\\persist\\m8-github\n' "$exec"
  printf '#   %s 1m -- powershell.exe -NoProfile -Command Remove-Item -Force C:\\HistqQA\\data\\m8-persist.ps1 -ErrorAction SilentlyContinue\n' "$exec"
  printf '#   %s 1m -- powershell.exe -NoProfile -Command "cmdkey.exe /list | Select-String Histq/; '"'"'listed'"'"'"\n' "$exec"
  cat <<'HEAD'
#   (expect only "listed"; then tell the user to revoke the Histq grant at github.com/settings/applications: a local
#   delete does not revoke it)
param([switch]$Force)
$ErrorActionPreference = 'Stop'
$g = 'C:\Program Files\Git\cmd\git.exe'
$p = 'C:\HistqQA\persist\m8-github'
HEAD
  printf '$id = %s\n' "$(ps_quote "$id")"
  cat <<'BODY'
$demo = "$p\demo"
if (-not (Test-Path $g)) { throw "no git at $g" }
if (Test-Path $p) {
  if (-not $Force) { throw ($p + ' already exists: run with -Force to reseed (Credential Manager is never touched)') }
  Remove-Item -Recurse -Force $p
}
New-Item -ItemType Directory -Force "$p\state", $demo | Out-Null
# The repo key is RepoKeys.RepoKey's form: the real path, backslashes, upper-case drive letter, no trailing separator.
# The profile is also the default one, so a key that misses still opens the repo on it.
$key = $demo.Replace('\', '\\')
[IO.File]::WriteAllText("$p\state\profiles.json", '{"profiles":[{"id":"' + $id + '","name":"QA M8 GitHub","color":"#3A8EE5","identity":{"name":"Histq QA M8","email":"qa-m8@histq.invalid"},"signing":{"none":{}},"signByDefault":false,"ssh":{"agent":{}}}],"repoProfiles":{"' + $key + '":"' + $id + '"},"defaultProfileID":"' + $id + '"}')
[IO.File]::WriteAllText("$p\state\preferences.json", '{"autoFetchMinutes":0}')
& $g init -q -b main $demo
if ($LASTEXITCODE) { throw "git init failed ($LASTEXITCODE)" }
& $g -C $demo config user.name 'Histq QA M8'
if ($LASTEXITCODE) { throw "git config user.name failed ($LASTEXITCODE)" }
& $g -C $demo config user.email 'qa-m8@histq.invalid'
if ($LASTEXITCODE) { throw "git config user.email failed ($LASTEXITCODE)" }
# Only the remote URL: no clone, no fetch (the PR pages need nothing else).
& $g -C $demo remote add origin 'https://github.com/Coprimal/histq-deep-demo.git'
if ($LASTEXITCODE) { throw "git remote add failed ($LASTEXITCODE)" }
'seeded ' + $p + ': profile ' + $id + ', origin ' + (& $g -C $demo remote get-url origin)
BODY
}

# pr-stub-repo: the repo of the -HistqPrRun stub run (M8 task 9.5), a PowerShell 5 script (ASCII) whose header
# comments hold the copy, run and launch lines. Its origin is a local bare repo: the stub maps the tab to stub/stub
# without reading remote URLs, and the merge step's prune (git ls-remote origin) and any fetch stay in the VM.
pr_stub_repo() {
  [ $# -eq 0 ] || usage
  cat <<'PS'
# Generated by windows/scripts/qa-data.sh pr-stub-repo: the repo of the -HistqPrRun stub run (plan
# 2026-12-04-windows-m8-hosting-prs, task 9.5). C:\HistqQA\data\m8-pr-stub\origin.git is a LOCAL bare origin (main,
# feature, refs/pull/1/head; main holds .github/pull_request_template.md for the Create Pull Request prefill);
# C:\HistqQA\data\m8-pr-stub\hosted\<owner>\<name>.git are bare copies of it, the GitHub stub's clone picker URLs
# (task 10.6); C:\HistqQA\data\m8-pr-stub\demo is the work repo whose origin is that path; the run's
# state folder C:\HistqQA\state\m8-pr-stub (-State: another one under C:\HistqQA\state) is made fresh with auto-fetch
# off. No github.com URL is needed: with -HistqGitHubStub YES the tab's HostingStore takes the stub's client and
# stub/stub before it reads any remote, through the remote named origin, so the merge's prune (git ls-remote origin)
# and any fetch never leave the VM. The stub's
# commit hashes are its own, not this repo's. Copy and run (ASCII, no BOM; -Force makes it again, before every run):
#   windows/scripts/qa-data.sh pr-stub-repo > ~/Downloads/HistqQA-data/m8-pr-stub.ps1 &&
#     "$VMPAL" --cli cp ~/Downloads/HistqQA-data/m8-pr-stub.ps1 'WinVM2:C:\HistqQA\data'
#   "$VMPAL" --cli exec "WinVM2" --timeout 2m -- powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\HistqQA\data\m8-pr-stub.ps1 -Force
# Launch the probe on it (vm-build's output; -AppArgs needs -Wait), then copy Probes\pr.json back and run check-pr:
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m8-pr-stub','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqGitHubStubDelay','300','-HistqPrRun','stub'
#   "$VMPAL" --cli cp 'WinVM2:C:\HistqQA\state\m8-pr-stub\Probes\pr.json' ~/Downloads/HistqQA-probes/ &&
#     windows/scripts/qa-data.sh check-pr ~/Downloads/HistqQA-probes/pr.json
# GitLab's stub run (task 12.3) on the same fixture, made again first (-Force; the tab takes gitlab.com stub/stub through
# origin before it reads any remote URL, so origin stays this local path; no -HistqStubPageSeed):
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m8-pr-stub','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqHostingStubKind','gitlab','-HistqGitHubStubDelay','300','-HistqPrRun','stub'
# The seeded variants of GitHub's and GitLab's stub runs (task 17.3: the review extras that need the seed's data, GitHub's
# hide, unhide and Apply on GitHub, GitLab's Apply suggestion), each on the fixture made again first:
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m8-pr-stub','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqStubPageSeed','YES','-HistqGitHubStubDelay','300','-HistqPrRun','stub'
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m8-pr-stub','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqHostingStubKind','gitlab','-HistqStubPageSeed','YES','-HistqGitHubStubDelay','300','-HistqPrRun','stub'
# Bitbucket Cloud's and Data Center's stub runs (task 14.3) the same way, the fixture made again before each (the tab
# takes bitbucket.org stub/stub or bitbucket.example.com PROJ/repo through origin; no -HistqStubPageSeed):
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m8-pr-stub','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqHostingStubKind','bitbucket','-HistqGitHubStubDelay','300','-HistqPrRun','stub'
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m8-pr-stub','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqHostingStubKind','bbdc','-HistqGitHubStubDelay','300','-HistqPrRun','stub'
# Azure DevOps's stub run (task 16.3) the same way, the fixture made again first (the tab takes dev.azure.com
# histq-demo/demo/demo through origin; the stub's #1 names this repo's real origin/main and origin/feature, so the Files
# tab's local diff runs real git on them: main holds long.txt and gone.txt, feature adds add.txt, removes gone.txt and
# changes long.txt's lines 10 and 40, where the stub's file threads are; no -HistqStubPageSeed):
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m8-pr-stub','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqHostingStubKind','azure','-HistqGitHubStubDelay','300','-HistqPrRun','stub'
# GitHub's merged variant (M9 task 13.5: #1 served merged; the merged box's Delete branch on the host and Revert, on the
# stub only), the fixture made again first with its own state folder (-State; no local feature, so "Delete on GitHub and
# Locally" is off), graded by check-pr <pr.json> --merged:
#   & C:\HistqQA\data\m8-pr-stub.ps1 -Force -State C:\HistqQA\state\m9-13-pr-merged | Select-Object -Last 1
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m9-13-pr-merged','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqPRMergeable','merged','-HistqGitHubStubDelay','300','-HistqPrRun','stub'
#   "$VMPAL" --cli cp 'WinVM2:C:\HistqQA\state\m9-13-pr-merged\Probes\pr.json' ~/Downloads/HistqQA-probes/ &&
#     windows/scripts/qa-data.sh check-pr ~/Downloads/HistqQA-probes/pr.json --merged
# Its sign-in run needs no fixture, only a fresh state folder (Credential Manager is per Windows user: the run seeds a
# random profile id and deletes its records):
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m8-signin-azure','-HistqGitHubStub','YES','-HistqHostingStubKind','azure','-HistqSignInRun','azure'
# M11 task 13.1's pull request AI runs (Resolve with AI, the header's AI menu; QaAIRun.cs QaAIPrRun) on the GitHub stub,
# the fixture made again first with -Conflict -Canary and the run's own state folder. -Conflict: main also changes
# long.txt's line 10 and gone.txt, so merging origin/main into feature stops on a text conflict, long.txt UU, after a
# modify/delete one, gone.txt, which Resolve with AI skips. -Canary <file>: the M9 canary (ai-fixture --canary's
# ~/Downloads/HistqQA-probes/m9/canary.txt, copied into the VM as a file, never on a command line) goes into
# private/x.txt, which a committed .aiignore (canary-private.txt, private/; M9's) excludes: added before feature
# branches off (the base line), then feature and main each add a canary line, so the merge also stops on private/x.txt
# (UU, sorted after long.txt: Resolve with AI still opens long.txt, the first conflict both sides have) and the pull
# request's diff (what Explain sends) changes it; graded by check-ai and check-ai-canary against that same canary file:
#   "$VMPAL" --cli cp ~/Downloads/HistqQA-probes/m9/canary.txt 'WinVM2:C:\HistqQA\data'
#   & C:\HistqQA\data\m8-pr-stub.ps1 -Force -Conflict -Canary C:\HistqQA\data\canary.txt -State C:\HistqQA\state\m11-13-pr-resolve-ai | Select-Object -Last 1
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m11-13-pr-resolve-ai','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqPRMergeable','false','-HistqGitHubStubDelay','300','-HistqAIStub','YES','-HistqKeychain','memory','-HistqAI','pr-resolve-ai'
#   & C:\HistqQA\data\m8-pr-stub.ps1 -Force -Conflict -Canary C:\HistqQA\data\canary.txt -State C:\HistqQA\state\m11-13-pr-explain | Select-Object -Last 1
#   & C:\Build\Histq\out\arm64\vm-install.ps1 -Folder C:\Build\Histq\out\arm64 -Wait -AppArgs '-HistqStateDir','C:\HistqQA\state\m11-13-pr-explain','-HistqOpen','C:\HistqQA\data\m8-pr-stub\demo','-HistqGitHubStub','YES','-HistqPRMergeable','false','-HistqGitHubStubDelay','300','-HistqAIStub','YES','-HistqKeychain','memory','-HistqAI','pr-explain'
# then, for each (<check> is m11-13-pr-resolve-ai or m11-13-pr-explain), copy back Probes\ai.json, ai.log and the bodies
# (Compress-Archive -Force -Path C:\HistqQA\state\<check>\ai-bodies -DestinationPath C:\HistqQA\state\<check>\ai-bodies.zip:
# the folder itself, as the M9 runners zip it, so each member is ai-bodies/NNNN.json, the name check-ai-canary counts)
# and grade:
#   "$VMPAL" --cli cp 'WinVM2:C:\HistqQA\state\<check>\Probes\ai.json' ~/Downloads/HistqQA-probes/m11/<check>/ (and ai.log, ai-bodies.zip)
#   windows/scripts/qa-data.sh check-ai ~/Downloads/HistqQA-probes/m11/<check>
#   windows/scripts/qa-data.sh check-ai-canary ~/Downloads/HistqQA-probes/m11/<check> ~/Downloads/HistqQA-probes/m9/canary.txt
# -State: the run's state folder (PowerShell's $State is $state below), made fresh too; the merged variant's own.
# -Conflict: main also changes long.txt's line 10 and gone.txt (M11 task 13.1); without it main stays an ancestor of
# feature (the other runs, Azure's files step among them, need that).
# -Canary <file> (with -Conflict only): a file holding the canary HISTQ_CANARY_<32 hex>; it is read here and written only
# into private/x.txt, never printed. The fixture is refused when a commit message holds it or its first 8 hex are in an
# object id (run again with -Force: the commits' times differ, so do the ids). Without -Canary nothing changes.
param([switch]$Force, [string]$State = 'C:\HistqQA\state\m8-pr-stub', [switch]$Conflict, [string]$Canary = '')
$ErrorActionPreference = 'Stop'
$g = 'C:\Program Files\Git\cmd\git.exe'
$root = 'C:\HistqQA\data\m8-pr-stub'
if ($State -notmatch '^C:\\HistqQA\\state\\[A-Za-z0-9-]+$') { throw ('-State ' + $State + ' is not a folder C:\HistqQA\state\<name>') }
$marker = ''
if ($Canary) {
  if (-not $Conflict) { throw '-Canary needs -Conflict' }
  if (-not (Test-Path -LiteralPath $Canary -PathType Leaf)) { throw ('-Canary ' + $Canary + ': no such file') }
  # Never printed: only the path appears in a message.
  $marker = ([IO.File]::ReadAllText($Canary)).Trim()
  if ($marker -cnotmatch '^HISTQ_CANARY_[0-9a-f]{32}$') { throw ('-Canary ' + $Canary + ' does not hold HISTQ_CANARY_<32 hex>') }
}
$origin = "$root\origin.git"
$demo = "$root\demo"
$hosted = "$root\hosted"
if (-not (Test-Path $g)) { throw "no git at $g" }
function Invoke-Git {
  & $g @args
  if ($LASTEXITCODE) { throw ('git ' + ($args -join ' ') + " failed ($LASTEXITCODE)") }
}
foreach ($folder in @($root, $state)) {
  if (Test-Path $folder) {
    if (-not $Force) { throw ($folder + ' already exists: run with -Force to make it again') }
    Remove-Item -Recurse -Force $folder
  }
}
New-Item -ItemType Directory -Force $root, $state | Out-Null
[IO.File]::WriteAllText("$state\preferences.json", '{"autoFetchMinutes":0}')
Invoke-Git init -q --bare -b main $origin
Invoke-Git init -q -b main $demo
Invoke-Git -C $demo config user.name 'Histq QA M8'
Invoke-Git -C $demo config user.email 'qa-m8@histq.invalid'
Invoke-Git -C $demo config commit.gpgsign false
# LF files as written (no CRLF warning on stderr from Git for Windows' autocrlf default).
Invoke-Git -C $demo config core.autocrlf false
[IO.File]::WriteAllText("$demo\README.md", "Histq QA stub pull request repo`n")
# The Create Pull Request form's template (task 10.6): on main from the first commit, so origin/main has it after the
# fetch below; the probe looks for its marker line.
New-Item -ItemType Directory -Force "$demo\.github" | Out-Null
[IO.File]::WriteAllText("$demo\.github\pull_request_template.md", "## Summary`n`nHistq QA pull request template marker`n`n- [ ] Tested`n")
# Azure DevOps's stub (task 16.3) diffs this repo's origin/main and origin/feature: long.txt (its file threads are on
# the new side's line 10 and the old side's line 40, each changed on feature) and gone.txt (removed on feature).
[IO.File]::WriteAllText("$demo\long.txt", ((1..50 | ForEach-Object { "line $_" }) -join "`n") + "`n")
[IO.File]::WriteAllText("$demo\gone.txt", "This file goes away on feature.`n")
Invoke-Git -C $demo add README.md .github/pull_request_template.md long.txt gone.txt
Invoke-Git -C $demo commit -q -m 'Initial commit'
if ($marker) {
  # M9's .aiignore and private/x.txt with its sentence (ai_canary_sentences' second line in qa-data.sh: keep in sync,
  # check-ai-canary looks for it) and the canary's base line, before feature branches off.
  New-Item -ItemType Directory -Force "$demo\private" | Out-Null
  [IO.File]::WriteAllText("$demo\.aiignore", "canary-private.txt`nprivate/`n")
  [IO.File]::WriteAllText("$demo\private\x.txt", "The second private file: kept out of every AI request.`nbase " + $marker + "`n")
  Invoke-Git -C $demo add .aiignore private/x.txt
  Invoke-Git -C $demo commit -q -m 'Add an .aiignore'
}
Invoke-Git -C $demo checkout -q -b feature
[IO.File]::WriteAllText("$demo\feature.txt", ((1..10 | ForEach-Object { "line $_" }) -join "`n") + "`n")
[IO.File]::WriteAllText("$demo\add.txt", "A new file on feature.`n")
[IO.File]::WriteAllText("$demo\long.txt", ((1..50 | ForEach-Object { if ($_ -eq 10) { 'line 10 says feature' } elseif ($_ -eq 40) { 'line 40 reworded' } else { "line $_" } }) -join "`n") + "`n")
Invoke-Git -C $demo rm -q gone.txt
Invoke-Git -C $demo add feature.txt add.txt long.txt
if ($marker) {
  # Feature's canary line: in the pull request's diff, and one side of private/x.txt's conflict.
  [IO.File]::AppendAllText("$demo\private\x.txt", 'feature ' + $marker + "`n")
  Invoke-Git -C $demo add private/x.txt
}
Invoke-Git -C $demo commit -q -m 'Add feature'
[IO.File]::WriteAllText("$demo\feature.txt", ((1..12 | ForEach-Object { "line $_" }) -join "`n") + "`n")
Invoke-Git -C $demo commit -q -a -m 'Polish feature'
Invoke-Git -C $demo checkout -q main
if ($Conflict) {
  # Both sides change long.txt's line 10 (a text conflict), and main changes gone.txt, which feature removes (a
  # modify/delete conflict, listed first).
  [IO.File]::WriteAllText("$demo\long.txt", ((1..50 | ForEach-Object { if ($_ -eq 10) { 'line 10 says main' } else { "line $_" } }) -join "`n") + "`n")
  [IO.File]::WriteAllText("$demo\gone.txt", "This file goes away on feature, and main changes it.`n")
  # Main's canary line at the same place as feature's: private/x.txt conflicts too (UU), after long.txt by path.
  if ($marker) { [IO.File]::AppendAllText("$demo\private\x.txt", 'main ' + $marker + "`n") }
  Invoke-Git -C $demo commit -q -a -m 'Change line 10 on main'
}
# The origin is the bare repo's local path: nothing of this repo's remote traffic leaves the VM.
Invoke-Git -C $demo remote add origin $origin
Invoke-Git -C $demo push -q -u origin main
Invoke-Git -C $demo push -q origin feature 'feature:refs/pull/1/head'
# No local feature (task 10.6): origin/feature is then its row's only badge, whole in the default 150 epx Branch / Tag
# column, so it draws #1's chip (a second badge on the row would leave only the first one drawn, without the chip).
Invoke-Git -C $demo branch -q -D feature
Invoke-Git -C $demo fetch -q origin
Invoke-Git -C $demo update-index -q --refresh
if ($marker) {
  # The canary only in private/x.txt: in no commit message, its first 8 hex in no object id (a sha in a body would read
  # as a partial marker), and the pull request's diff changes private/x.txt (Explain's diff has it to leave out).
  if (((& $g -C $demo log --all --format=%B) -join "`n").Contains($marker)) { throw 'a commit message holds the canary' }
  $ids = (& $g -C $demo cat-file --batch-all-objects '--batch-check=%(objectname)') -join "`n"
  if ($LASTEXITCODE) { throw "git cat-file failed ($LASTEXITCODE)" }
  if ($ids.Contains($marker.Substring(13, 8))) { throw 'the canary''s first 8 hex are in an object id: run again with -Force' }
  $changed = @(& $g -C $demo diff --name-only origin/main...origin/feature)
  if ($LASTEXITCODE -or -not ($changed -ccontains 'private/x.txt')) { throw 'the pull request''s diff does not change private/x.txt' }
}
# The GitHub stub's clone picker (GET /user/repos, task 10.6): each listed repository's clone_url is a local bare copy
# of the origin under $hosted (GitHubStub.HostedClones), so a clone picked there never reaches the network.
foreach ($repo in @('acme/api-gateway', 'acme/design-system', 'acme/infra', 'stub/dotfiles', 'stub/stub')) {
  $owner, $name = $repo -split '/'
  New-Item -ItemType Directory -Force "$hosted\$owner" | Out-Null
  Invoke-Git clone -q --bare $origin "$hosted\$owner\$name.git"
}
'made ' + $demo + ': origin ' + (& $g -C $demo remote get-url origin) + ', origin refs ' + ((& $g -C $origin for-each-ref --format='%(refname)') -join ' ') + '; clone list ' + $hosted + '; state ' + $state + $(if ($marker) { '; .aiignore excludes private/x.txt (the canary at its base line and on both sides)' } else { '' })
PS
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

# The menus' destructive items (M8 task 19.3): red exactly where the Mac's MenuEntry is destructive (GraphMenus.swift at
# 76522de: Discard All Changes…, Drop Stash…, Reset › Hard…, a branch's, remote branch's or tag's Delete…, a remote's
# Push Mirror… and Remove…, a worktree's Remove… and Force Remove…, a submodule's Remove…), nothing else red (a submenu
# never), and each red item's automation name its text. A commit row's menu holds the ref menus of the refs at it (its
# "Branch main" and "Remote Branch origin/main" submenus), so their Delete… items are red there too.
MAC_RED = {
    "branch": [r"Delete .+…"],
    "remote-branch": [r"Delete .+ from .+…"],
    "tag": [r"Delete .+…"],
    "commit": [r"Hard…", r"Delete .+…"],
    "wip": [r"Discard All Changes…"],
    "stash": [r"Drop Stash…"],
    "remote": [r"Push Mirror to .+…", r"Remove .+…"],
    "worktree": [r"(Force )?Remove .+…"],
    "submodule": [r"Remove…"],
}
menus = probe.get("menus")
menus = {m.get("id"): m for m in menus if isinstance(m, dict)} if isinstance(menus, list) else {}
for menu_id, patterns in MAC_RED.items():
    menu = menus.get(menu_id)
    items = menu.get("items") if isinstance(menu, dict) else None
    items = [i for i in items if isinstance(i, dict)] if isinstance(items, list) else []
    if not (isinstance(menu, dict) and menu.get("built") is True and items):
        grade(False, f"menu {menu_id}: built with items", menu.get("built") if isinstance(menu, dict) else None)
        continue

    def expected(item):
        text = item.get("text")
        return item.get("isSubmenu") is False and isinstance(text, str) \
            and any(re.fullmatch(pattern, text) for pattern in patterns)

    red = [i.get("text") for i in items if i.get("red") is True]
    want = [i.get("text") for i in items if expected(i)]
    print(f"INFO  menu {menu_id}: {len(items)} items, red {v(json.dumps(red))}")
    grade(bool(want) and red == want, f"menu {menu_id}: red exactly on the Mac's destructive items",
          {"red": red, "expected": want})
    unnamed = [i.get("text") for i in items if expected(i) and i.get("automationName") != i.get("text")]
    grade(not unnamed, f"menu {menu_id}: each destructive item's automation name is its text", unnamed)
    others = [(i.get("text"), i.get("automationName")) for i in items
              if not expected(i) and i.get("automationName") != i.get("text")]
    if others:
        print(f"INFO  menu {menu_id}: other items whose automation name is not their text: {v(json.dumps(others))}")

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

# Real key presses and clicks for the M10 exit (task 4.4; phase 6's exit-m10-plan reuses this list). CDP key events
# go to the page, not through the WebView2 accelerator path real keys take, so each of these is a vmpal_act key press
# or click in the Windows VM on a QA build (record the keyboard layout; no crash.log after):
#   - the command bar's Terminal toggle: shows and hides the drawer, checked while shown, greyed on a Welcome tab
#   - View > Show Terminal / Hide Terminal (the title flips once the shell started), and the terminal's focus after it
#   - Ctrl+` from the graph shows the drawer and focuses the terminal; Ctrl+` from the terminal hides it once (one
#     toggle, not two) and the graph takes the focus; Ctrl+` from the file editor's text toggles too
#   - with two tabs open, the terminal focused: Ctrl+W and Ctrl+T reach the shell (no tab closes or opens), Ctrl+Q
#     reaches the shell (the app stays open)
#   - Ctrl+Z, Ctrl+S and Ctrl+N reach the shell: the undo journal, the editor and the windows are unchanged
#   - Esc with a diff open above the drawer reaches the shell and the diff stays
#   - Ctrl+F reaches the shell and the graph's search stays closed
#   - F10 and a lone Alt reach the shell and no app menu opens
#   - Ctrl+Tab twice from the terminal: each press switches the tab once
#   - Shift+Insert pastes the clipboard through the host (no ESC reaches the shell)
#   - drag and drop of text onto the terminal: nothing is typed into the shell
#   - hide the drawer, re-show it with the command bar's Terminal button, then type: keys reach the shell (cursor
#     solid); again with View > Show Terminal
#   - click elsewhere (the graph, the commit box, a search field) right after opening: the focus stays where clicked
#   - cold first Start: click into the commit box ~1.5 s after Start while the page loads: the focus stays there
#   - cold first Start: press Ctrl+` and start typing at once: the terminal takes the focus when ready
#   - cold first Start: press Ctrl+` then Ctrl+F at once and type: the graph search keeps the focus after the page loads
check_terminal() {
  local dir="" kind=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --case)
        [ $# -ge 2 ] || usage
        kind="$2"
        shift 2
        ;;
      -*) usage ;;
      *)
        [ -z "$dir" ] || usage
        dir="$1"
        shift
        ;;
    esac
  done
  [ -n "$dir" ] && [ -n "$kind" ] || usage
  has_word "$kind" "env tab-close window-close remount cat5mb-hidden osc52 osc8 cat5mb keys new-tab buttons paste settings" || usage
  [ -d "$dir" ] || die "no such folder: $dir"
  python3 -I - "$dir" "$kind" <<'PY'
import json
import math
import os
import re
import sys

folder, case = sys.argv[1:3]
MISSING = object()
failed = False


def v(value, limit=300):
    """A VM value as printed (null for none): control characters blanked, at most <limit> characters."""
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def show(value):
    """A graded value: a boolean, a number or null as JSON, "missing", else only its type."""
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return type(value).__name__


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value) and value >= 0


def integer(value):
    return isinstance(value, int) and not isinstance(value, bool) and value >= 0


name = f"terminal-{case}.json"
path = next((p for p in (os.path.join(folder, name), os.path.join(folder, "Probes", name),
                         os.path.join(folder, "Probes\\" + name)) if os.path.isfile(p)), None)
probe = None
if path is not None:
    try:
        with open(path, encoding="utf-8-sig") as f:
            probe = json.load(f)
    except (OSError, ValueError):
        probe = None
if not isinstance(probe, dict):
    print(f"FAIL  {v(folder)} holds a readable {name} object (or Probes/{name})")
    print("check-terminal: FAIL")
    sys.exit(1)

# (key, test, limit): "true" / "false" a JSON boolean, "==" / "<=" / ">=" a non-negative integer or number.
COMMON = [("controlSeen", "true", None), ("nonOriginRequests", "==", 0), ("droppedMessages", "==", 0),
          ("cspViolations", "==", 0)]
CLOSE = [("shellAliveBeforeClose", "true", None), ("grandchildAliveBeforeClose", "true", None),
         ("closed", "true", None), ("shellGoneMs", "<=", 2000), ("grandchildGoneMs", "<=", 2000)]
CASES = {
    "env": [("profileBound", "true", None), ("profileIsSeeded", "true", None), ("nameMatchesProfile", "true", None),
            ("shellSeesPath", "true", None), ("absentMark", "true", None), ("absentGitHelper", "true", None),
            ("absentSshHelper", "true", None), ("absentConfigPair", "true", None)],
    "tab-close": [("secondTab", "true", None)] + CLOSE,
    "window-close": [("secondWindow", "true", None)] + CLOSE,
    "remount": [("markerShownLive", "true", None), ("evicted", "true", None), ("shellSurvivedUnmount", "true", None),
                ("subscribedBeforeReady", "true", None), ("markerReplayed", "true", None),
                ("inputBeforeReplayDone", "==", 0), ("replayInputDropped", ">=", 1),
                ("answeredAfterRemount", "true", None)],
    "cat5mb-hidden": [("secondTab", "true", None), ("switchedBeforeEnd", "true", None),
                      ("hiddenUntilSentinel", "true", None), ("ringSentinelMs", "<=", 10000),
                      ("pausesWhileHidden", "==", 0), ("pausedAfterHide", "false", None),
                      ("sentinelDrawnAfterShow", "true", None)],
    "osc52": [("clipboardSet", "true", None), ("osc52Hits", ">=", 1), ("clipboardUnchanged", "true", None)],
    "osc8": [("linksFound", "==", 3), ("linksRecorded", "==", 1), ("webLinkRecorded", "true", None),
             ("browserLaunched", "==", 0)],
    "cat5mb": [("catDoneMs", "<=", 5000), ("maxHostFrameGapMs", "<=", 100), ("maxPageFrameGapMs", "<=", 100)],
    "keys": [("secondTab", "true", None), ("graphFocusedBefore", "true", None), ("shownByRootKey", "true", None),
             ("terminalFocused", "true", None), ("textareaActive", "true", None), ("toggleShortcuts", "==", 1),
             ("stateChangesOnKey", "==", 1), ("hiddenByTerminalKey", "true", None), ("focusBackToGraph", "true", None),
             ("reopenedByRootKey", "true", None), ("terminalFocusedAfterReopen", "true", None),
             ("ctrlWToShell", "true", None), ("ctrlTToShell", "true", None), ("ctrlNToShell", "true", None),
             ("tabsUnchanged", "true", None), ("windowsUnchanged", "true", None), ("nextTabShortcuts", "==", 1),
             ("tabSwitched", "true", None)],
    "new-tab": [("settingOn", "true", None), ("openedTabFound", "true", None), ("openedShown", "true", None),
                ("openedPending", "true", None), ("openedNoShell", "true", None), ("placeholderMounted", "true", None),
                ("restoredTabs", ">=", 1), ("restoredShowNone", "true", None),
                ("startedFromPlaceholder", "true", None)],
    "buttons": [("buttonEnabledOnRepo", "true", None), ("menuShowWhenHidden", "true", None),
                ("checkedWhenPending", "true", None), ("menuShowWhenPending", "true", None),
                ("buttonShows", "true", None), ("checkedFollowsShow", "true", None),
                ("menuHideWhenStarted", "true", None), ("menuHides", "true", None),
                ("uncheckedAfterMenuHide", "true", None), ("menuShowAfterHide", "true", None),
                ("menuShows", "true", None), ("checkedAfterMenuShow", "true", None), ("buttonHides", "true", None),
                ("buttonClicks", "==", 2), ("menuClicks", "==", 2), ("buttonDisabledOnWelcome", "true", None),
                ("menuDisabledOnWelcome", "true", None)],
    "paste": [("clipboardCleared", "true", None), ("syntheticPastePrevented", "true", None),
              ("syntheticDropPrevented", "true", None), ("syntheticInputBytes", "==", 0),
              ("syntheticPasteRequests", "==", 1), ("clipboardSet", "true", None), ("hostPasteRequests", "==", 1),
              ("pasteInputFiltered", "true", None), ("pasteInputInjected", "false", None),
              ("ringHasFiltered", "true", None), ("ringHasEscForm", "false", None)],
    "settings": [("paneSameFrame", "true", None), ("openToPaneFrameMs", ">=", 0), ("fontCount", ">=", 1),
                 ("fontReached", "true", None), ("sizeReached", "true", None), ("gridResizedWithSize", "true", None),
                 ("cursorReached", "true", None), ("boldReached", "true", None), ("optionsKept", "true", None),
                 ("samePid", "true", None), ("sameView", "true", None)],
}
# keys: the file editor's rows only when the repo had a file to edit (editorChecked a boolean either way).
if case == "keys":
    checked = probe.get("editorChecked", MISSING)
    if checked is True:
        CASES[case] += [("editorFocused", "true", None), ("editorToggled", "true", None)]
    elif checked is False:
        print("INFO  editorChecked false: no root-level file to edit, the editor rows skipped")
    else:
        print(f"FAIL  editorChecked a boolean: {show(checked)}")
        failed = True
MS = {"shellGoneMs", "grandchildGoneMs", "ringSentinelMs", "catDoneMs", "maxHostFrameGapMs", "maxPageFrameGapMs",
      "openToPaneFrameMs"}

print(f"INFO  shell: {v(probe.get('shell'))}, shellChoice: {v(probe.get('shellChoice'))}, "
      f"controlParts: {show(probe.get('controlParts', MISSING))}, views: {show(probe.get('views', MISSING))}")
print(f"INFO  ok: {show(probe.get('ok', MISSING))}, exit: {show(probe.get('exit', MISSING))}, "
      f"failedStep: {v(probe.get('failedStep'))}, error: {v(probe.get('error'))}")
steps = probe.get("steps")
print(f"INFO  steps: {v(','.join(s for s in steps if isinstance(s, str)) if isinstance(steps, list) else None)}")
same = probe.get("case", MISSING) == case
print(f"{'PASS' if same else 'FAIL'}  case {case}: {v(probe.get('case'))}")
failed |= not same
for key, test, limit in COMMON + CASES[case]:
    value = probe.get(key, MISSING)
    if test in ("true", "false"):
        ok = value is (test == "true")
        label = f"{key} {test}"
    else:
        kind = number if key in MS else integer
        ok = value is not MISSING and kind(value) and (
            value <= limit if test == "<=" else value >= limit if test == ">=" else value == limit)
        label = f"{key} {test} {limit}"
    print(f"{'PASS' if ok else 'FAIL'}  {label}: {show(value)}")
    failed |= not ok
crash = probe.get("crash", MISSING)
print(f"{'PASS' if crash is False else 'FAIL'}  crash false: {show(crash)}")
failed |= crash is not False
verdict, step = probe.get("ok", MISSING), probe.get("failedStep")
agrees = verdict is True and step is None
print(f"{'PASS' if agrees else 'FAIL'}  runner verdict ok true, failedStep null: ok {show(verdict)}, failedStep {v(step)}")
failed |= not agrees
for key in ("dsrInRing", "osc52InRing", "renderer", "columns", "rows", "hostFrames", "pageFrames", "pasteBracketed",
            "selectedInCall", "openToFirstFrameMs", "paneAtFirstFrame", "fontsAtPaneFrame", "rowsAtPaneFrame"):
    if key in probe:
        value = probe[key]
        print(f"INFO  {key}: {v(value) if isinstance(value, str) else show(value)}")
print("check-terminal: FAIL" if failed else "check-terminal: PASS")
sys.exit(1 if failed else 0)
PY
}

check_terminal_gate() {
  [ $# -eq 1 ] || usage
  [ -d "$1" ] || die "no such folder: $1"
  python3 -I - "$1" <<'PY'
import json
import math
import os
import re
import sys

folder = sys.argv[1]
MISSING = object()
failed = False


def v(value, limit=300):
    """A VM value as printed (null for none): control characters blanked, at most <limit> characters."""
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def show(value):
    """A graded value: a boolean, a number or null as JSON, "missing", else only its type."""
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return type(value).__name__


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value) and value >= 0


def integer(value):
    return isinstance(value, int) and not isinstance(value, bool) and value >= 0


path = next((p for p in (os.path.join(folder, "terminal-gate.json"),
                         os.path.join(folder, "Probes", "terminal-gate.json"),
                         os.path.join(folder, "Probes\\terminal-gate.json")) if os.path.isfile(p)), None)
probe = None
if path is not None:
    try:
        with open(path, encoding="utf-8-sig") as f:
            probe = json.load(f)
    except (OSError, ValueError):
        probe = None
if not isinstance(probe, dict):
    print(f"FAIL  {v(folder)} holds a readable terminal-gate.json object (or Probes/terminal-gate.json)")
    print("check-terminal-gate: FAIL")
    sys.exit(1)

print(f"INFO  shell: {v(probe.get('shell'))}, renderer: {v(probe.get('renderer'))}")
print(f"INFO  ok: {show(probe.get('ok', MISSING))}, exit: {show(probe.get('exit', MISSING))}, "
      f"failedStep: {v(probe.get('failedStep'))}, error: {v(probe.get('error'))}")
rows = [
    ("echoP95Ms", "<=", 50, number),
    ("echoMedianMs", "<=", 25, number),
    ("firstPromptWarmMs", "<=", 1500, number),
    ("firstPromptMs", "<=", 3000, number),
    ("maxHostFrameGapMs", "<=", 100, number),
    ("maxPageFrameGapMs", "<=", 100, number),
    ("catDoneMs", "<=", 5000, number),
    ("echoSamples", ">=", 200, integer),
    ("nonOriginRequests", "==", 0, integer),
    ("droppedMessages", "==", 0, integer),
]
for key, op, limit, kind in rows:
    value = probe.get(key, MISSING)
    ok = value is not MISSING and kind(value) and (
        value <= limit if op == "<=" else value >= limit if op == ">=" else value == limit)
    print(f"{'PASS' if ok else 'FAIL'}  {key} {op} {limit}: {show(value)}")
    failed |= not ok
crash = probe.get("crash", MISSING)
print(f"{'PASS' if crash is False else 'FAIL'}  crash false: {show(crash)}")
failed |= crash is not False
verdict, step = probe.get("ok", MISSING), probe.get("failedStep")
agrees = verdict is True and step is None
print(f"{'PASS' if agrees else 'FAIL'}  runner verdict ok true, failedStep null: ok {show(verdict)}, failedStep {v(step)}")
failed |= not agrees
for key in ("catHostSentinelMs", "hostShellEchoMedianMs", "hostShellEchoP95Ms", "replayInputDropped", "osc52",
            "exitCode", "warm"):
    print(f"INFO  {key}: {show(probe.get(key, MISSING))}")
print("check-terminal-gate: FAIL" if failed else "check-terminal-gate: PASS")
sys.exit(1 if failed else 0)
PY
}

# check_layout <dir> [--baseline <dir>]: grades -HistqLayoutProbe runs (see usage notes above).
check_layout() {
  local dir="" base="" matrix=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --baseline)
        [ $# -ge 2 ] || usage
        base="$2"
        shift 2
        ;;
      --matrix)
        matrix=1
        shift
        ;;
      -*) usage ;;
      *)
        [ -z "$dir" ] || usage
        dir="$1"
        shift
        ;;
    esac
  done
  [ -n "$dir" ] || usage
  python3 -I - "$dir" "$base" "$matrix" <<'PY'
import json
import math
import os
import re
import sys

folder, baseline, matrix = sys.argv[1:4]
failed = False
AREAS = ["sidebar", "graph", "detail", "diff", "conflictEditor", "hostedPr", "terminal", "fileList"]
EXPECTED = {
    "graph": ["sidebar", "graph", "detail"],
    "files": ["sidebar", "graph", "detail", "fileList"],
    "diff": ["sidebar", "detail", "diff", "fileList"],
    "terminal": ["sidebar", "graph", "detail", "terminal"],
    "hostedPr": ["sidebar", "hostedPr"],
    "conflict": ["sidebar", "detail", "conflictEditor"],
}
NAME = re.compile(r"^(?:Probes\\)?layout-([A-Za-z0-9_-]{1,64})\.json$")


def v(value, limit=300):
    """A VM value as printed (null for none): control characters blanked, at most <limit> characters."""
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def rect(value):
    """A {x, y, w, h} with finite numbers and a positive size, else None."""
    if not isinstance(value, dict) or not all(number(value.get(k)) for k in "xywh"):
        return None
    return value if value["w"] > 0 and value["h"] > 0 else None


def size(value):
    """A {w, h} with positive finite numbers, else None."""
    ok = isinstance(value, dict) and all(number(value.get(k)) and value[k] > 0 for k in "wh")
    return (value["w"], value["h"]) if ok else None


def text(r):
    return "null" if r is None else f"{r['x']},{r['y']} {r['w']}x{r['h']}"


def probes(where):
    """{case: path} of the layout-<case>.json files in <where> or <where>/Probes (or named "Probes\\layout-...")."""
    found = {}
    for sub in (where, os.path.join(where, "Probes")):
        if not os.path.isdir(sub):
            continue
        for name in sorted(os.listdir(sub)):
            match = NAME.match(name)
            path = os.path.join(sub, name)
            if match and os.path.isfile(path):
                found.setdefault(match.group(1), path)
    return found


def load(path):
    try:
        with open(path, encoding="utf-8-sig") as f:
            data = json.load(f)
    except (OSError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def row(ok, label):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {label}")
    failed |= not ok


runs = probes(folder)
if not runs:
    print(f"FAIL  {v(folder)} holds a readable layout-<case>.json (or Probes/layout-<case>.json)")
    print("check-layout: FAIL")
    sys.exit(1)
bases = probes(baseline) if baseline else {}
if baseline and not bases:
    row(False, f"baseline {v(baseline)} holds a layout-<case>.json (or Probes/layout-<case>.json)")

MAIN = {"graph": "graph", "files": "graph", "diff": "diff", "terminal": "terminal", "hostedPr": "hostedPr",
        "conflict": "conflictEditor"}
PANES = {"diff": "diff", "conflict": "conflictEditor", "hostedPr": "hostedPr"}
EPS = 0.05


def preset(probe):
    return probe.get("preset") if probe.get("preset") is not None else "classic"


def plain(probe):
    """A classic run with both side panels shown: graded as the classic baseline is."""
    return preset(probe) == "classic" and probe.get("showSidebar") is not False and probe.get("showDetail") is not False


def classic_ref(asked):
    """The states of a plain classic run of the same requested size in <dir> or the baseline, else None."""
    for path in list(runs.values()) + list(bases.values()):
        ref = load(path)
        if ref and plain(ref) and ref.get("ok") is True and size(ref.get("requestedClientSize")) == asked \
                and isinstance(ref.get("states"), dict):
            return ref["states"]
    return None


def shown_rect(states, state, name):
    return rect(states.get(state, {}).get(name)) if isinstance(states.get(state), dict) else None


def placement(case, probe, states, asked):
    """Per-preset rows of a run that is not plain classic."""
    kind = preset(probe)
    hidden = [a for a in ("sidebar", "detail")
              if kind == "focus" or probe.get("show" + a[0].upper() + a[1:]) is False]
    print(f"INFO  {case}: preset {v(kind)}, hidden {','.join(hidden) or 'none'}")
    for state, main in MAIN.items():
        if not isinstance(states.get(state), dict):
            row(False, f"{case} {state}: state measured")
            continue
        row(shown_rect(states, state, main) is not None, f"{case} {state}: {main} present")
        shown = [a for a in hidden if shown_rect(states, state, a) is not None]
        if hidden:
            row(not shown, f"{case} {state}: hidden {','.join(hidden)} null" + (f" (shown: {','.join(shown)})" if shown else ""))
    if kind == "stacked":
        for state in MAIN:
            graph = shown_rect(states, state, "graph")
            row(graph is not None, f"{case} {state}: stacked keeps the graph visible: {text(graph)}")
            pane = shown_rect(states, state, PANES[state]) if state in PANES else None
            if state in PANES:
                ok = graph is not None and pane is not None and pane["y"] >= graph["y"] + graph["h"] - EPS \
                    and pane["x"] >= graph["x"] - EPS and pane["x"] + pane["w"] <= graph["x"] + graph["w"] + EPS
                row(ok, f"{case} {state}: {PANES[state]} below the graph in its x-range: {text(pane)} vs graph {text(graph)}")
    elif kind == "columns":
        graph, detail, diff = (shown_rect(states, "diff", a) for a in ("graph", "detail", "diff"))
        row(graph is not None, f"{case} diff: columns keeps the graph visible: {text(graph)}")
        row(detail is not None and diff is not None and diff["x"] >= detail["x"] + detail["w"] - EPS,
            f"{case} diff: diff right of the detail: {text(diff)} vs detail {text(detail)}")
    elif kind == "focus":
        ref = classic_ref(asked)
        if ref is None:
            row(False, f"{case}: a classic run of size {v(asked)} in the folder or the baseline (focus widths)")
        else:
            for state, name in (("graph", "graph"), ("diff", "diff")):
                mine, theirs = shown_rect(states, state, name), shown_rect(ref, state, name)
                row(mine is not None and theirs is not None and mine["w"] > theirs["w"],
                    f"{case} {state}: {name} wider than classic's: {text(mine)} vs {text(theirs)}")


def extras(case, probe):
    """Rows of every run in --matrix: the tab switch, persistence and Focus memory."""
    kind = preset(probe)
    print(f"INFO  {case}: presetAtStart {v(probe.get('presetAtStart'))}, stackedSplit {v(probe.get('stackedSplit'))}, "
          f"columnsWidths {v(probe.get('columnsWidths'))}, presetAtEnd {v(probe.get('presetAtEnd'))}")
    switch = probe.get("tabSwitch") if isinstance(probe.get("tabSwitch"), dict) else {}
    row(switch.get("preset") == kind, f"{case} tabSwitch: preset kept: {v(switch.get('preset'))} (run {v(kind)})")
    before = switch.get("before") if isinstance(switch.get("before"), dict) else None
    after = switch.get("after") if isinstance(switch.get("after"), dict) else None
    if before is None or after is None:
        row(False, f"{case} tabSwitch: areas measured before and after")
    else:
        diffs = []
        for name in AREAS:
            a, b = rect(before.get(name)), rect(after.get(name))
            if (a is None) != (b is None) or (a and any(a[k] != b[k] for k in "xywh")):
                diffs.append(f"{name} {text(a)} vs {text(b)}")
        row(rect(before.get("diff")) is not None and not diffs,
            f"{case} tabSwitch: diff open and areas equal before and after (+-0 epx)" + (": " + "; ".join(diffs) if diffs else ""))
    match = re.match(r"^persist-(\d+)$", case)
    if match and int(match.group(1)) <= 1:
        print(f"INFO  {case}: the first launch (presetAtStart {v(probe.get('presetAtStart'))}); persist-2 proves it")
        row("persist-2" in runs, f"{case}: persist-2 (relaunched on its state folder) in the folder")
    elif match:
        prev_case = f"persist-{int(match.group(1)) - 1}"
        prev = load(runs[prev_case]) if prev_case in runs else None
        want = None if prev is None else prev.get("presetAtEnd") if prev.get("presetAtEnd") is not None \
            else prev.get("preset")
        row(probe.get("presetAtStart") == want and want not in (None, "classic"),
            f"{case}: presetAtStart {v(probe.get('presetAtStart'))} equals {prev_case}'s preset {v(want)}, not classic")
    if kind == "focus":
        before_focus, back = probe.get("presetBeforeFocus"), probe.get("focusReturnedTo")
        row(before_focus is not None and back == before_focus and back != "focus",
            f"{case}: Focus again returned to presetBeforeFocus: {v(back)} vs {v(before_focus)}")
        if before_focus == "classic":
            print(f"INFO  {case}: presetBeforeFocus is classic (Focus's fallback too); run focus after a stacked run")

for case, path in runs.items():
    probe = load(path)
    row(probe is not None, f"{case}: readable JSON object")
    if probe is None:
        continue
    row(probe.get("case") == case, f"{case}: case {v(probe.get('case'))}")
    print(f"INFO  {case}: exit {v(probe.get('exit'))}, failedStep {v(probe.get('failedStep'))}, "
          f"error {v(probe.get('error'))}, refusal {v(probe.get('refusal'))}")
    steps = probe.get("steps")
    print(f"INFO  {case}: steps {v(','.join(s for s in steps if isinstance(s, str)) if isinstance(steps, list) else None)}")
    work = probe.get("workArea")
    print(f"INFO  {case}: workArea {text(rect(work)) if rect(work) else v(work)}, dpiScale {v(probe.get('dpiScale'))}")
    ok = probe.get("ok") is True and probe.get("failedStep") is None
    row(ok, f"{case}: runner verdict ok true, failedStep null: ok {json.dumps(probe.get('ok'))}")
    asked, actual = size(probe.get("requestedClientSize")), size(probe.get("actualClientSize"))
    row(asked is not None and asked == actual,
        f"{case}: actual client size equals the requested one: requested {v(asked)}, actual {v(actual)}")
    states = probe.get("states") if isinstance(probe.get("states"), dict) else {}
    if matrix:
        extras(case, probe)
        if not plain(probe):
            placement(case, probe, states, asked)
            continue
    for state, needed in EXPECTED.items():
        areas = states.get(state)
        if not isinstance(areas, dict):
            row(False, f"{case} {state}: state measured")
            continue
        missing = [a for a in needed if rect(areas.get(a)) is None]
        row(not missing, f"{case} {state}: areas {','.join(needed)} present"
            + (f" (missing or empty: {','.join(missing)})" if missing else ""))

    if not baseline:
        continue
    if case not in bases:
        row(False, f"{case}: baseline has layout-{case}.json")
        continue
    ref = load(bases[case])
    if ref is None:
        row(False, f"{case}: baseline layout-{case}.json readable")
        continue
    ref_asked = size(ref.get("requestedClientSize"))
    row(ref_asked == asked, f"{case}: requested client size equals the baseline's: {v(asked)} vs {v(ref_asked)}")
    ref_states = ref.get("states") if isinstance(ref.get("states"), dict) else {}
    for state in EXPECTED:
        mine = states.get(state) if isinstance(states.get(state), dict) else {}
        theirs = ref_states.get(state) if isinstance(ref_states.get(state), dict) else {}
        if not mine or not theirs:
            row(False, f"{case} {state}: measured in both runs")
            continue
        diffs = []
        for area in AREAS:
            a, b = rect(mine.get(area)), rect(theirs.get(area))
            if (a is None) != (b is None) or (a and any(a[k] != b[k] for k in "xywh")):
                diffs.append(f"{area} {text(a)} vs {text(b)}")
        row(not diffs, f"{case} {state}: rects equal the baseline (+-0 epx)"
            + (": " + "; ".join(diffs) if diffs else ""))

print("check-layout: FAIL" if failed else "check-layout: PASS")
sys.exit(1 if failed else 0)
PY
}

check_html() {
  [ $# -ge 1 ] && [ $# -le 2 ] || usage
  [ $# -eq 1 ] || [ "$2" = "--interactive" ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$1" "${2:-}" <<'PY'
import json
import re
import sys

path = sys.argv[1]
interactive = sys.argv[2] == "--interactive"
QA_LINK = "https://example.com/qa-link"
try:
    with open(path, encoding="utf-8-sig") as f:
        probe = json.load(f)
except (OSError, ValueError) as error:
    probe = str(error)
failed = False


def v(value, limit=300):
    """A VM value as printed: control characters blanked, at most <limit> characters."""
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def integer_is(value, expected):
    return isinstance(value, int) and not isinstance(value, bool) and value == expected


def at_most(value, limit):
    return number(value) and value <= limit


def obj(value):
    return value if isinstance(value, dict) else {}


def grade(gate, ok, label, value):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  ({gate}) {label}: {v(json.dumps(value), 700)}")
    failed |= not ok


if not isinstance(probe, dict):
    print(f"FAIL  {v(path)} is a JSON object: {v(json.dumps(probe if isinstance(probe, str) else type(probe).__name__))}")
    print("check-html: FAIL")
    sys.exit(1)

print(f"INFO  mode: {v(probe.get('mode'))}, build: {v(probe.get('buildConfig'))}, "
      f"WebView2 runtime: {v(probe.get('webViewRuntimeVersion'))}")
print(f"INFO  rasterizationScale: {v(probe.get('rasterizationScale'))}, dpi: {v(probe.get('dpi'))}, "
      f"devicePixelRatio: {v(probe.get('devicePixelRatio'))}, client: {v(probe.get('clientSize'))}, "
      f"warmReadyMs: {v(probe.get('warmReadyMs'))}, tookOverWarmView: {v(probe.get('tookOverWarmView'))}")
print(f"INFO  WebView2 browser arguments: {v(json.dumps(probe.get('browserArguments')))}")
print(f"INFO  big page WebView2: maxViewDip {v(probe.get('maxViewDip'))}, shiftMethod {v(probe.get('shiftMethod'))}, "
      f"reAnchors {v(probe.get('reAnchors'))}")
errors = probe.get("errors") if isinstance(probe.get("errors"), list) else []
print(f"INFO  ok: {v(probe.get('ok'))}, finished: {v(probe.get('finished'))}, lastStep: {v(probe.get('lastStep'))}, "
      f"errors: {len(errors)}")
for error in errors:
    print(f"INFO  error: {v(error)}")

pages = [page for page in probe.get("pages", []) if isinstance(page, dict)] \
    if isinstance(probe.get("pages"), list) else []
for page in pages:
    counters = obj(page.get("counters"))
    print(f"INFO  page {v(page.get('key'))}: bytes {v(page.get('htmlBytes'))}, loadToMeasuredMs "
          f"{v(page.get('loadToMeasuredMs'))}, showMs {v(page.get('showMs'))}, height {v(page.get('contentHeight'))}, "
          f"slots {v(page.get('slotCount'))}/{v(page.get('expectedSlots'))}, overlays {v(page.get('overlaysPlaced'))}, "
          f"tookOverWarm {v(page.get('tookOverWarm'))}, served {v(counters.get('documentsServed'))}, "
          f"denied {v(counters.get('requestsDenied'))}, measureError {v(page.get('measureError'))}")
width = obj(probe.get("widthChange"))
print(f"INFO  width change: {v(width.get('fromWidth'))} -> {v(width.get('shrunkWidth'))} in "
      f"{v(width.get('shrinkMs'))} ms (height {v(width.get('heightBefore'))} -> {v(width.get('shrunkHeight'))}), back "
      f"{v(width.get('backWidth'))} in {v(width.get('backMs'))} ms (height {v(width.get('backHeight'))})")

# The run itself: ended (not a checkpoint) with no error.
grade("run", probe.get("ok") is True and probe.get("finished") is True, "ok and finished",
      {"ok": probe.get("ok"), "finished": probe.get("finished"), "errors": len(errors)})

# (a) The locked-down page: no page script, no connection to the probe's loopback listener (every load the hostile
# page names goes there), its <base href> ignored, links recorded only and only after a real click (the file's mode:
# none in an auto run, the QA link once in an interactive one); the logger alive (every load served its document, the
# hostile page's meta refresh cancelled as a top-level navigation, the host's own script answered).
hostile = obj(probe.get("hostile"))
hostile_counters = obj(hostile.get("counters"))
mode = probe.get("mode")
urls = probe.get("recordedUrls")
url_list = [u for u in urls if isinstance(u, str)] if isinstance(urls, list) else None
schemes = sorted({u.split(":", 1)[0].lower() for u in url_list}) if url_list is not None else None
expected_urls = [QA_LINK] if mode == "interactive" else []
served = [obj(page.get("counters")).get("documentsServed") for page in pages]
cancelled = hostile_counters.get("navigationsCancelled")
port = hostile.get("loopbackPort")
a_ok = (integer_is(hostile.get("pageScriptRuns"), 0)
        and hostile.get("hostScriptOk") is True
        and integer_is(hostile.get("loopbackConnections"), 0)
        and isinstance(port, int) and not isinstance(port, bool) and 1 <= port <= 65535
        and integer_is(hostile.get("outboundRequests"), 0)
        and hostile.get("baseUriKept") is True
        and len(served) >= 4 and all(number(s) and s >= 1 for s in served)
        and number(cancelled) and cancelled >= 1
        and probe.get("recordOnly") is True
        and integer_is(probe.get("launched"), 0)
        and mode in ("auto", "interactive")
        and urls == expected_urls)
grade("a", a_ok, "no page script, no connection to the loopback listener, base URL kept, logger alive (the refresh "
      "cancelled), links recorded only and only after a real click",
      {"pageScriptRuns": hostile.get("pageScriptRuns"), "hostScriptOk": hostile.get("hostScriptOk"),
       "loopbackConnections": hostile.get("loopbackConnections"), "loopbackPort": port,
       "outboundRequests": hostile.get("outboundRequests"), "baseUriKept": hostile.get("baseUriKept"),
       "documentsServedPerLoad": served,
       "requestsSeen": hostile_counters.get("requestsSeen"), "requestsDenied": hostile_counters.get("requestsDenied"),
       "navigationsStarted": hostile_counters.get("navigationsStarted"), "navigationsCancelled": cancelled,
       "newWindowsCancelled": hostile_counters.get("newWindowsCancelled"),
       "recordOnly": probe.get("recordOnly"), "launched": probe.get("launched"), "mode": mode,
       "recordedUrls": len(url_list) if url_list is not None else None, "recordedSchemes": schemes,
       "recordedAsExpected": urls == expected_urls,
       "expected": "the QA link once" if mode == "interactive" else "none"})
print(f"INFO  (a) frame navigations cancelled (not graded): {v(hostile_counters.get('frameNavigationsCancelled'))}")
loopback_requests = hostile.get("loopbackRequests") if isinstance(hostile.get("loopbackRequests"), list) else []
for hit in [h for h in loopback_requests if isinstance(h, dict)]:
    print(f"INFO  (a) loopback connection at {v(hit.get('ms'))} ms: {v(hit.get('firstBytes'), 200)}")

# (b) The 2.5 MB page loaded and measured.
big = next((page for page in pages if page.get("key") == "big"), {})
b_ok = (number(big.get("htmlBytes")) and big.get("htmlBytes") > 2 * 1024 * 1024
        and not big.get("measureError") and number(big.get("contentHeight")) and big.get("contentHeight") > 0
        and number(big.get("loadToMeasuredMs")) and big.get("loadToMeasuredMs") > 0
        and number(big.get("slotCount")) and big.get("slotCount") == big.get("expectedSlots"))
grade("b", b_ok, "the 2.5 MB page loaded and measured",
      {"htmlBytes": big.get("htmlBytes"), "loadToMeasuredMs": big.get("loadToMeasuredMs"),
       "contentHeight": big.get("contentHeight"), "slotCount": big.get("slotCount"),
       "expectedSlots": big.get("expectedSlots"), "measureError": big.get("measureError")})

# (c) Overlays on their slots after a 1000 DIP scroll, and a slot's paint under its overlay (epx: the capture's
# physical px over its px per DIP).
scroll = obj(probe.get("scroll"))
paint = obj(scroll.get("paint"))
scroll_window = obj(scroll.get("window"))
# The on-screen measure (window capture) counts whenever the probe recorded one: an error there is a FAIL.
has_window = "window" in scroll or "windowCaptureError" in scroll or "windowPaintOffsetEpx" in scroll
# The reading after a re-anchor (the 2.5 MB page at 50,000 DIPs) counts whenever the probe recorded one.
has_reanchor = "reanchor" in scroll
reanchor = obj(scroll.get("reanchor"))
reanchor_ok = (number(reanchor.get("offset")) and abs(reanchor.get("offset") - 50000) <= 0.01
               and number(reanchor.get("reAnchors")) and reanchor.get("reAnchors") >= 1
               and not reanchor.get("captureError") and at_most(reanchor.get("overlayOffset"), 1)
               and at_most(reanchor.get("paintOffsetEpx"), 1) and reanchor.get("settled") is not False)
c_ok = (number(scroll.get("offset")) and abs(scroll.get("offset") - 1000) <= 0.01
        and number(scroll.get("placements")) and scroll.get("placements") > 0
        and at_most(scroll.get("maxOverlayOffset"), 1)
        and number(scroll.get("paintOffsetPx")) and at_most(scroll.get("paintOffsetEpx"), 1)
        and (not has_window or (not scroll.get("windowCaptureError")
                                and at_most(scroll.get("windowPaintOffsetEpx"), 1)
                                and scroll.get("windowSettled") is not False))
        and (not has_reanchor or reanchor_ok))
grade("c", c_ok, "overlay and paint (preview and on screen) within 1 epx after a 1000 DIP scroll, and after a "
      "re-anchor at 50,000 DIPs when recorded",
      {"offset": scroll.get("offset"), "placements": scroll.get("placements"),
       "maxOverlayOffset": scroll.get("maxOverlayOffset"), "paintSlot": scroll.get("paintSlot"),
       "paintOffsetPx": scroll.get("paintOffsetPx"), "paintOffsetEpx": scroll.get("paintOffsetEpx"),
       "windowPaintOffsetPx": scroll.get("windowPaintOffsetPx"),
       "windowPaintOffsetEpx": scroll.get("windowPaintOffsetEpx") if has_window else "not recorded",
       "windowPaintWaitMs": scroll.get("windowPaintWaitMs"), "windowSettled": scroll.get("windowSettled"),
       "windowSettleMs": scroll.get("windowSettleMs"), "previewPaintWaitMs": paint.get("paintWaitMs"),
       "windowCaptureError": scroll.get("windowCaptureError"), "clientOffset": scroll_window.get("clientOffset"),
       "captureOrigin": scroll_window.get("origin"),
       "captureScaleX": paint.get("captureScaleX"), "rasterizationScale": probe.get("rasterizationScale"),
       "dpi": probe.get("dpi"), "captureError": paint.get("captureError"),
       "reanchor": {"offset": reanchor.get("offset"), "reAnchors": reanchor.get("reAnchors"),
                    "shiftMethod": reanchor.get("shiftMethod"), "anchorTop": reanchor.get("anchorTop"),
                    "anchorWaitMs": reanchor.get("anchorWaitMs"), "anchorError": reanchor.get("anchorError"),
                    "lastReAnchorMs": reanchor.get("lastReAnchorMs"), "slot": reanchor.get("slot"),
                    "docShift": reanchor.get("docShift"),
                    "overlayOffset": reanchor.get("overlayOffset"), "paintOffsetPx": reanchor.get("paintOffsetPx"),
                    "paintOffsetEpx": reanchor.get("paintOffsetEpx"), "paintWaitMs": reanchor.get("paintWaitMs"),
                    "settled": reanchor.get("settled"), "settleMs": reanchor.get("settleMs"),
                    "captureError": reanchor.get("captureError")} if has_reanchor else "not recorded"})

# (d) A parked revisit.
revisit = obj(probe.get("revisit"))
d_ok = (revisit.get("swapped") is True and integer_is(revisit.get("parkedBefore"), 2)
        and number(revisit.get("revisitMs")) and revisit.get("revisitMs") <= 80)
# The first painted frame of each on-screen reading: before it settled, never graded.
print(f"INFO  (c) first painted frame (not graded): 1000 DIP {v(scroll.get('windowFirstOffsetEpx'))} epx, "
      f"re-anchor {v(reanchor.get('firstOffsetEpx'))} epx (settled {v(reanchor.get('paintOffsetEpx'))} epx after "
      f"{v(reanchor.get('settleMs'))} ms)")
grade("d", d_ok, "parked revisit within 80 ms",
      {"swapped": revisit.get("swapped"), "parkedBefore": revisit.get("parkedBefore"),
       "revisitMs": revisit.get("revisitMs")})

# (e) A real wheel and a real click (interactive only).
if interactive:
    inter = obj(probe.get("interactive"))
    qa_links = url_list.count(QA_LINK) if url_list is not None else None
    wheel2 = obj(probe.get("wheel2"))
    e_ok = (mode == "interactive"
            and probe.get("wheel") == "ok" and number(inter.get("offsetBefore")) and number(inter.get("offsetAfter"))
            and inter.get("offsetAfter") != inter.get("offsetBefore")
            and number(inter.get("wheelForwarded")) and inter.get("wheelForwarded") >= 1
            and probe.get("linkClick") == "ok" and integer_is(inter.get("qaLinkRecorded"), 1) and qa_links == 1
            and wheel2.get("result") == "ok" and number(wheel2.get("offsetBefore"))
            and number(wheel2.get("offsetAfter")) and wheel2.get("offsetAfter") != wheel2.get("offsetBefore")
            and number(wheel2.get("wheelForwarded")) and wheel2.get("wheelForwarded") >= 1)
    grade("e", e_ok, "a real wheel scrolled the outer ScrollViewer, a real click recorded the QA link once, and a "
          "second real wheel did so on the 2.5 MB page at 50,000 DIPs",
          {"mode": mode, "wheel": probe.get("wheel"), "offsetBefore": inter.get("offsetBefore"),
           "offsetAfter": inter.get("offsetAfter"), "wheelForwarded": inter.get("wheelForwarded"),
           "linkClick": probe.get("linkClick"), "qaLinkRecorded": inter.get("qaLinkRecorded"),
           "qaLinksInRecordedUrls": qa_links, "linksHandedOff": inter.get("linksHandedOff"),
           "screenBox": inter.get("screenBox"),
           "wheel2": {"result": wheel2.get("result"), "offsetBefore": wheel2.get("offsetBefore"),
                      "offsetAfter": wheel2.get("offsetAfter"), "wheelForwarded": wheel2.get("wheelForwarded"),
                      "reAnchors": wheel2.get("reAnchors"), "anchorTop": wheel2.get("anchorTop"),
                      "anchorWaitMs": wheel2.get("anchorWaitMs"), "screenBox": wheel2.get("screenBox")}
           if "wheel2" in probe else "not recorded"})
else:
    print(f"INFO  (e) not graded without --interactive (wheel: {v(probe.get('wheel'))}, "
          f"linkClick: {v(probe.get('linkClick'))}, wheel2: {v(obj(probe.get('wheel2')).get('result'))})")

# (f) The 2.5 MB page at its end.
# Graded on the window capture (what is on screen); the page's own preview is info only.
end = obj(probe.get("end"))
end_window = obj(end.get("window"))
# The diag paint sweep: the big page painted, its slot within 1 epx, at every outer offset swept.
diag = obj(probe.get("diag"))
sweep = [r for r in diag.get("sweep", []) if isinstance(r, dict)] if isinstance(diag.get("sweep"), list) else []
sweep_ok = (isinstance(diag.get("sweep"), list) and len(sweep) >= 1 and len(sweep) == len(diag.get("sweep"))
            and not diag.get("sweepError")
            and all(r.get("painted") is True and at_most(r.get("slotPaintOffsetEpx"), 1) and not r.get("error")
                    and r.get("settled") is not False for r in sweep))
f_ok = (not end.get("captureError") and "window" in end
        and end.get("lastBlockPainted") is True and at_most(end.get("lastSlotPaintOffsetEpx"), 1)
        and at_most(end.get("lastOverlayOffset"), 1)
        and number(end.get("offset")) and number(end.get("scrollableHeight")) and end.get("scrollableHeight") > 0
        and abs(end.get("offset") - end.get("scrollableHeight")) <= 0.5
        and end.get("settled") is not False
        and sweep_ok)
grade("f", f_ok, "on screen, the 2.5 MB page's last band painted at its end and the last slot within 1 epx, and "
      "every diag sweep offset painted with its slot within 1 epx",
      {"captureError": end.get("captureError"), "lastBlockPainted": end.get("lastBlockPainted"),
       "sampledColor": end.get("sampledColor"), "bandMagentaSamples": end_window.get("bandMagentaSamples"),
       "bandSamples": end_window.get("bandSamples"), "lastSlot": end.get("lastSlot"),
       "lastSlotGapToBand": end.get("lastSlotGapToBand"), "lastSlotPaintOffsetPx": end.get("lastSlotPaintOffsetPx"),
       "lastSlotPaintOffsetEpx": end.get("lastSlotPaintOffsetEpx"), "lastOverlayOffset": end.get("lastOverlayOffset"),
       "paintWaitMs": end.get("paintWaitMs"), "viewportCenterColor": end_window.get("viewportCenterColor"),
       "offset": end.get("offset"), "scrollableHeight": end.get("scrollableHeight"),
       "captureSize": end_window.get("captureSize"), "clientOffset": end_window.get("clientOffset"),
       "captureOrigin": end_window.get("origin"), "anchorTop": end.get("anchorTop"),
       "docShift": end.get("docShift"), "anchorWaitMs": end.get("anchorWaitMs"),
       "settled": end.get("settled"), "settleMs": end.get("settleMs"),
       "sweep": {"rows": len(sweep), "sweepError": diag.get("sweepError"),
                 "painted": sum(1 for r in sweep if r.get("painted") is True),
                 "within1Epx": sum(1 for r in sweep if at_most(r.get("slotPaintOffsetEpx"), 1)),
                 "notSettled": sum(1 for r in sweep if r.get("settled") is False),
                 "rowErrors": sum(1 for r in sweep if r.get("error"))}})
print(f"INFO  (f) first painted frame (not graded): last slot {v(end.get('firstOffsetEpx'))} epx (settled "
      f"{v(end.get('lastSlotPaintOffsetEpx'))} epx after {v(end.get('settleMs'))} ms)")
print(f"INFO  (f) preview (not graded): size {v(end.get('previewPngSize'))}, band {v(end.get('previewBandColor'))}, "
      f"error {v(end.get('previewError'))}")

# The diagnostics after (f): the sweep rows (graded with (f) above) and the rest, printed only.
if not diag:
    print("INFO  diag: not recorded")
else:
    if diag.get("sweepError"):
        print(f"INFO  diag sweep: {v(diag.get('sweepError'))}")
    for row in [r for r in diag.get("sweep", []) if isinstance(r, dict)] if isinstance(diag.get("sweep"), list) else []:
        wanted = "end" if row.get("end") is True else row.get("wanted")
        print(f"INFO  diag sweep {v(wanted)}: offset {v(row.get('offset'))}, anchorTop {v(row.get('anchorTop'))}, "
              f"docShift {v(row.get('docShift'))}, anchorWaitMs {v(row.get('anchorWaitMs'))}, slot {v(row.get('slot'))}, "
              f"painted {v(row.get('painted'))}, paintWaitMs {v(row.get('paintWaitMs'))}, "
              f"firstOffsetEpx {v(row.get('firstOffsetEpx'))} (not graded), settled {v(row.get('settled'))} after "
              f"{v(row.get('settleMs'))} ms, "
              f"slotPaintOffsetEpx {v(row.get('slotPaintOffsetEpx'))}, centre {v(row.get('viewportCenterColor'))}"
              + (f", error {v(row.get('error'))}" if row.get("error") else ""))
    print(f"INFO  diag maxTextureHint (physical px): {v(diag.get('maxTextureHint'))}")
    leak_rows = [r for r in diag.get("leak", []) if isinstance(r, dict)] if isinstance(diag.get("leak"), list) else []
    if not leak_rows:
        print("INFO  diag leak: not recorded")
    for row in leak_rows:
        lines = row.get("requestLines") if isinstance(row.get("requestLines"), list) else []
        print(f"INFO  diag leak {v(row.get('kind'))}: connections {v(row.get('connections'))}, port {v(row.get('port'))}, "
              f"request lines {v(json.dumps([v(line, 200) for line in lines]), 700)}"
              + (f", error {v(row.get('error'))}" if row.get("error") else ""))
    for row in [r for r in diag.get("far", []) if isinstance(r, dict)] if isinstance(diag.get("far"), list) else []:
        print(f"INFO  diag far view below a {v(row.get('spacer'))} DIP spacer: layerTop {v(row.get('layerTop'))}, "
              f"offset {v(row.get('offset'))}, slot {v(row.get('slot'))}, farPainted {v(row.get('farPainted'))}, "
              f"farPaintOffsetEpx {v(row.get('farPaintOffsetEpx'))}, paintWaitMs {v(row.get('paintWaitMs'))}, "
              f"centre {v(row.get('viewportCenterColor'))}"
              + (f", error {v(row.get('error'))}" if row.get("error") else ""))
    host = obj(diag.get("hostScroll"))
    print(f"INFO  diag host scroll (prlike, overflow hidden): window.scrollTo(0, 5000) -> scrollY "
          f"{v(host.get('scrollToY'))}, slot moved {v(host.get('scrollToMoved'))}; scrollingElement.scrollTop = 5000 -> "
          f"{v(host.get('scrollTopY'))}, slot moved {v(host.get('scrollTopMoved'))}; reset {v(host.get('resetY'))} "
          f"(wanted {v(host.get('wantedY'))}: anchorTop {v(host.get('anchorTop'))}, "
          f"shiftMethod {v(host.get('shiftMethod'))})"
          + (f", error {v(host.get('error'))}" if host.get("error") else ""))

print("check-html: FAIL" if failed else "check-html: PASS")
sys.exit(1 if failed else 0)
PY
}

check_oprun() {
  [ $# -ge 1 ] && [ $# -le 2 ] || usage
  [ $# -eq 1 ] || [ "$2" = "--selection" ] || usage
  [ -f "$1" ] || die "no such file: $1"
  python3 -I - "$1" "${2:-}" <<'PY'
import json
import sys

with open(sys.argv[1], encoding="utf-8-sig") as f:
    probe = json.load(f)
selection_mode = sys.argv[2] == "--selection"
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


def resolve_differences(want, got, path):
    """A resolve's undo while an operation is stopped: differences() without the missing index tree (an index with
    conflicts) and without the resolved file's worktree hash (checkout -m writes its conflict markers labelled
    ours/theirs, not HEAD/<branch>), plus the conflicted paths and the unmerged stage blobs exactly."""
    def without(state):
        return dict(state, worktree=[f for f in state.get("worktree") or [] if f.get("path") != path])
    out = [d for d in differences(without(want), without(got), True) if not d.startswith("no index tree")]
    if (want.get("conflicted") or []) != (got.get("conflicted") or []):
        out.append(f"conflicted {want.get('conflicted') or []} != {got.get('conflicted') or []}")
    stages = [sorted((u.get("path"), u.get("stage"), u.get("mode"), u.get("blob")) for u in s.get("unmerged") or [])
              for s in (want, got)]
    if stages[0] != stages[1]:
        out.append(f"unmerged {stages[0]} != {stages[1]}")
    return out


# Not journaled: never in an undo group (an undo after them undoes the op before).
NOT_JOURNALED = ("ff", "abort", "merge-tool")
# May stop on conflicts (or a rebase-i's edit row), leaving the operation in progress.
STOPPING = ("merge", "rebase", "pick", "revert", "continue", "skip", "rebase-i")
checked = 0
before = None
# The state before an op that stopped: the continue or skip that completes it is undone back to it, an abort
# restores it.
stopped = None
# A resolve group was checked during the stop: a stop left open after it is no FAIL.
resolve_checked = False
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
            abort_check, stopped, resolve_checked = None, None, False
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
            print(f"INFO  {label}: resolved (no undo pair: the continue or skip after it drops the resolve)")
        elif nxt is not None and op == "ff" and step.get("result") == "ok":
            print(f"INFO  {label}: done (not journaled, no undo pair)")
        elif nxt is not None and op == "merge-tool" and step.get("result") == "ok":
            # Not journaled: the path must be conflicted in the state before it and resolved and staged (no unmerged
            # stage left) in the state after it.
            words = (step.get("step") or "").split(" ")
            path = words[1] if len(words) > 1 else None
            sides = {u.get("stage"): u.get("blob") for u in ((before or {}).get("state") or {}).get("unmerged") or []
                     if u.get("path") == path}
            if not sides:
                print(f"FAIL  {label}: {path} not conflicted in the state before it{why}")
                failed = True
            elif path in (after.get("conflicted") or []) or any(u.get("path") == path for u in after.get("unmerged") or []):
                print(f"FAIL  {label}: {path} still conflicted after it{why}")
                failed = True
            else:
                now = next((f.get("hash") for f in after.get("worktree") or [] if f.get("path") == path), None)
                side = {2: "ours", 3: "theirs"}.get(next((k for k in (3, 2) if sides.get(k) == now), None), "neither side")
                print(f"PASS  {label}: {path} resolved and staged by the tool, the file = {side} (not journaled)")
                checked += 1
                if stopped is not None:
                    resolve_checked = True
        elif selection_mode and step.get("result") == "ok":
            print(f"INFO  {label}: done (--selection: only its state's selection is checked){why}")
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
        before, stopped, resolve_checked = stopped, None, False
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
        if op == "resolve":
            # Journaled only while an operation is stopped and both sides have the file (stages 2 and 3).
            words = (step.get("step") or "").split(" ")
            path = words[1] if len(words) > 1 else None
            had = {u.get("stage") for u in was.get("unmerged") or [] if u.get("path") == path}
            if not was.get("operation") or not {2, 3} <= had:
                problems.append(f"no operation stopped with stages 2 and 3 of {path} before it")
            elif path in (done.get("conflicted") or []) \
                    or any(u.get("path") == path for u in done.get("unmerged") or []):
                problems.append(f"{path} still conflicted after it")
            problems += [f"after undo: {d}" for d in resolve_differences(was, undone, path)]
            # Redo as usual, the file's bytes too; other paths may still be conflicted (no index tree on both sides).
            problems += [f"after redo: {d}" for d in resolve_differences(done, redone, None)]
            if not problems:
                resolve_checked = True
        else:
            if not differences(was, done, stash_ref):
                problems.append("the op changed nothing")
            problems += [f"after undo: {d}" for d in differences(was, undone, stash_ref)]
            problems += [f"after redo: {d}" for d in differences(done, redone, stash_ref)]
    before = group[5]
    print(f"{'FAIL' if problems else 'PASS'}  {label}" + (": " + "; ".join(problems) if problems else ""))
    failed = failed or bool(problems)



def short(selected):
    if selected and len(selected) == 40 and all(c in "0123456789abcdef" for c in selected):
        return selected[:7]
    return selected


# The selection (dropVanishedSelection): each state that recorded one, against the state before it. git's own
# "dirty" (status --porcelain) says whether the WIP row should show; an older output's "wipRow" stands in for it.
previous = None
selections = 0
for step in steps:
    state = step.get("state") or {}
    if kind(step) != "state" or "selected" not in state:
        continue
    selections += 1
    label = f"step {step.get('index')} 'state' selection"
    selected, head = state.get("selected"), state.get("head")
    dirty = state.get("dirty") if isinstance(state.get("dirty"), bool) else state.get("wipRow") is True
    first = previous is None
    if state.get("selectionSettled") is not True:
        # Strict for the --selection runs (fresh copies, every step through the tab); INFO for the others.
        text = f"{label}: the graph did not show git's HEAD and WIP row within 10 s (selected {short(selected)})"
        if selection_mode:
            print("FAIL  " + text)
            failed = True
        else:
            print("INFO  " + text)
        previous = selected
        continue
    if first:
        allowed, why = ["wip" if dirty else head], "the default row"
    elif previous == "wip":
        # A step that cleans and dirties the tree again (an autostash) may have moved it to HEAD meanwhile.
        allowed, why = (["wip", head] if dirty else [head]), "after the WIP row" + ("" if dirty else ", gone")
    elif previous.startswith("stash "):
        listed = previous[len("stash "):] in (state.get("stashes") or [])
        allowed, why = [previous if listed else head], "after a stash" + ("" if listed else ", gone")
    else:
        allowed, why = None, "after another row"
    if first and not selection_mode:
        # Only a fresh run's first state is the launch's default row.
        ok = selected != "none" or not head
        print(f"{'PASS' if ok else 'FAIL'}  {label}: {short(selected)} (the first state)")
    elif allowed is not None:
        ok = selected in allowed
        print(f"{'PASS' if ok else 'FAIL'}  {label}: " + (f"{short(selected)} ({why})" if ok else
              f"selected {short(selected)}, expected {' or '.join(short(a) or 'none' for a in allowed)} ({why})"))
    else:
        ok = not (selected == "none" and head)
        print(f"{'PASS' if ok else 'FAIL'}  {label}: " + (f"{short(selected)} ({why})" if ok else
              f"nothing selected while HEAD exists ({why})"))
    failed = failed or not ok
    checked += 1
    previous = selected
if selection_mode and selections == 0:
    print("FAIL  --selection: no state recorded a selection")
    failed = True

if stopped is not None and not resolve_checked:
    print("FAIL  a stopped op was neither continued, skipped nor aborted in a checked group")
    failed = True
elif stopped is not None:
    print("INFO  the stopped op is left open after its resolve group")
if checked == 0:
    print("FAIL  no <op>;state;undo;state;redo;state group, abort or refusal to check")
    failed = True
sys.exit(1 if failed else 0)
PY
}

check_shortcuts() {
  [ $# -eq 1 ] || usage
  [ -d "$1" ] || die "no such folder: $1"
  python3 -I - "$1" <<'PY'
import json
import os
import re
import sys

folder = sys.argv[1]
MISSING = object()
failed = False
PENDING = {"createBranch", "openInTerminal"}
# The default keys (KeyBindings.cs Defaults, Display form): Global commands resolve at the root.
GLOBAL = {
    "settings": ["Ctrl+,"], "keyboardShortcuts": ["Ctrl+/"], "commandPalette": ["Ctrl+K", "Ctrl+P"],
    "newWindow": ["Ctrl+Shift+N"], "newTab": ["Ctrl+T", "Ctrl+N"], "open": ["Ctrl+O"], "save": ["Ctrl+S"],
    "closeTab": ["Ctrl+W"], "reopenClosedTab": ["Ctrl+Shift+T"], "closeWindow": ["Ctrl+Shift+W"], "find": ["Ctrl+F"],
    "toggleTerminal": ["Ctrl+`"], "toggleSidebar": ["Ctrl+J"], "toggleDetail": ["Ctrl+Alt+J"],
    "layoutFocus": ["Ctrl+Alt+F"], "zoomIn": ["Ctrl+=", "Ctrl++"], "zoomOut": ["Ctrl+-"], "actualSize": ["Ctrl+0"],
    "nextTab": ["Ctrl+Tab"], "previousTab": ["Ctrl+Shift+Tab"],
    **{f"tab{n}": [f"Ctrl+{n}"] for n in range(1, 10)},
    "fetchAll": ["Ctrl+L"], "createBranch": ["Ctrl+B"], "fileHistory": ["Ctrl+Shift+H"],
    "openInTerminal": ["Ctrl+Alt+T"], "showInFinder": ["Ctrl+Alt+O"],
}
# The Commit group: only with the WIP panel shown (wip), never at the root.
COMMIT = {
    "commit": ["Ctrl+Enter"], "stageAllAndCommit": ["Ctrl+Shift+Enter"], "stageAll": ["Ctrl+Shift+S"],
    "unstageAll": ["Ctrl+Shift+U"], "focusCommitMessage": ["Ctrl+Shift+M"],
}
# Table and In Context keys: their own views', never the root's.
NOT_ROOT = {
    "nextCommit": ["J"], "previousCommit": ["K"], "firstCommit": ["Ctrl+Up"], "lastCommit": ["Ctrl+Down"],
    "stageFile": ["S"], "unstageFile": ["U"], "contextEscape": ["Esc"], "contextCommentSubmit": ["Ctrl+Enter"],
    "contextAmendMessage": ["Ctrl+Enter"], "contextPreviousMatch": ["Shift+Enter"],
}
FIXED = {"Ctrl+Z": "undo", "Ctrl+Y": "redo", "Ctrl+Shift+Z": "redo", "Ctrl+Q": "exit", "F10": "appMenu",
         "Shift+F10": None}
TERMINAL = {"Ctrl+`": "toggleTerminal", "Ctrl+Tab": "nextTab", "Ctrl+Shift+Tab": "previousTab",
            "Ctrl+Shift+N": "newWindow", "Ctrl+Shift+T": "reopenClosedTab", "Ctrl+Shift+W": "closeWindow",
            "Ctrl+,": "settings", **{f"Ctrl+{n}": f"tab{n}" for n in range(1, 10)},
            "Ctrl+W": None, "Ctrl+C": None, "Ctrl+T": None, "Ctrl+Z": None, "F10": None}
TEXT = {"Ctrl+Alt+F": None, "Ctrl+Alt+J": None, "Ctrl+Z": None, "Ctrl+F": "find", "Ctrl+S": "save"}


def v(value, limit=300):
    """A VM value as printed (null for none): control characters blanked, at most <limit> characters."""
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def show(value):
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return v(value, 80) if isinstance(value, str) else type(value).__name__


def row(ok, text, info=False):
    global failed
    print(f"{'INFO-PASS' if ok and info else 'PASS' if ok else 'FAIL'}  {text}")
    failed |= not ok


name = "shortcuts.json"
path = next((p for p in (os.path.join(folder, name), os.path.join(folder, "Probes", name),
                         os.path.join(folder, "Probes\\" + name)) if os.path.isfile(p)), None)
probe = None
if path is not None:
    try:
        with open(path, encoding="utf-8-sig") as f:
            probe = json.load(f)
    except (OSError, ValueError):
        probe = None
if not isinstance(probe, dict):
    print(f"FAIL  {v(folder)} holds a readable {name} object (or Probes/{name})")
    print("check-shortcuts: FAIL")
    sys.exit(1)

refused = probe.get("refused", MISSING)
row(refused is False, f"not refused: {show(refused)} {v(probe.get('refusal')) if refused is True else ''}".rstrip())
if refused is True:
    print("check-shortcuts: FAIL")
    sys.exit(1)
verdict, step = probe.get("ok", MISSING), probe.get("failedStep")
row(verdict is True and step is None,
    f"runner verdict ok true, failedStep null: ok {show(verdict)}, failedStep {v(step)}, error {v(probe.get('error'))}")
for key in ("overridesAtStart", "overridesAtEnd"):
    value = probe.get(key, MISSING)
    row(value == 0 and value is not False, f"{key} 0: {show(value)}")


def section(key):
    """The probe's list of row objects under <key>; FAIL (and []) when missing or empty."""
    rows = probe.get(key, MISSING)
    if not isinstance(rows, list) or not rows or not all(isinstance(r, dict) for r in rows):
        row(False, f"{key}: a non-empty list of rows: {show(rows)}")
        return []
    return rows


# commands: every expected (id, combo, context) exactly once, nothing else.
expected = {}
for table, scope in ((GLOBAL, "global"), (COMMIT, "commit"), (NOT_ROOT, None)):
    for cid, combos in table.items():
        for combo in combos:
            if scope == "global":
                expected[(cid, combo, "root")] = cid
            elif scope == "commit":
                expected[(cid, combo, "wip")] = cid
                expected[(cid, combo, "root")] = None
            else:
                expected[(cid, combo, "root")] = None
seen = set()
graded = resolved_ok = 0
for r in section("commands"):
    key = (r.get("id"), r.get("combo"), r.get("context"))
    label = f"{v(key[0], 40)} {v(key[1], 30)} [{v(key[2], 10)}] -> {show(r.get('resolved', MISSING))}"
    if key not in expected or key in seen:
        row(False, f"{label}: {'a repeated' if key in seen else 'an unexpected'} row")
        continue
    seen.add(key)
    want, got = expected[key], r.get("resolved", MISSING)
    pending = r.get("pending", False) is True
    want_pending = want is not None and want in PENDING
    ok = got == want and got is not MISSING and pending == want_pending
    graded += 1
    resolved_ok += ok
    note = "resolved, handler pending" if want_pending else f"expected {show(want)}"
    if pending != want_pending:
        note += f", pending {show(r.get('pending', MISSING))}"
    row(ok, f"{label}: {note}", info=want_pending)
for key in sorted(set(expected) - seen, key=str):
    row(False, f"{key[0]} {key[1]} [{key[2]}]: no row")
total = len(expected)
row(graded == total and resolved_ok == total,
    f"commands: {resolved_ok} of {total} rows resolved as expected ({100 * resolved_ok // max(total, 1)} %)")
unbound = probe.get("unbound", MISSING)
listed = ", ".join(v(u, 40) for u in unbound) if isinstance(unbound, list) else show(unbound)
print(f"INFO  unbound (no default key): {listed}")


def keyed(key, table, context):
    """A section whose rows are keyed by combo: every combo in <table> once, resolved as it says."""
    rows = {}
    for r in section(key):
        combo = r.get("combo")
        if combo in rows or combo not in table or r.get("context") != context:
            row(False, f"{key} {v(combo, 30)} [{v(r.get('context'), 10)}]: an unexpected or repeated row")
            continue
        rows[combo] = r
    for combo, want in table.items():
        r = rows.get(combo)
        got = MISSING if r is None else r.get("resolved", MISSING)
        row(got == want and got is not MISSING, f"{key} {combo} [{context}] -> {show(got)}: expected {show(want)}")


keyed("fixedKeys", FIXED, "root")
keyed("terminal", TERMINAL, "terminal")
keyed("text", TEXT, "text")

# override: New Tab set to Ctrl+Shift+K (live, menu text too), then reset.
over = probe.get("override", MISSING)
if not isinstance(over, dict):
    row(False, f"override: an object: {show(over)}")
else:
    row(over.get("combo") == "Ctrl+Shift+K", f"override combo Ctrl+Shift+K: {show(over.get('combo', MISSING))}")
    for key in ("refusal", "conflictWith"):
        got = over.get(key, MISSING)
        row(got is None, f"override {key} null: {show(got)}")
    wants = {
        "afterSet": {"overrideResolves": "newTab", "ctrlTResolves": None, "ctrlNResolves": None,
                     "display": "Ctrl+Shift+K", "menuText": "Ctrl+Shift+K"},
        "afterReset": {"overrideResolves": None, "ctrlTResolves": "newTab", "ctrlNResolves": "newTab",
                       "display": "Ctrl+T", "menuText": "Ctrl+T"},
    }
    for phase, fields in wants.items():
        read = over.get(phase, MISSING)
        if not isinstance(read, dict):
            row(False, f"override {phase}: an object: {show(read)}")
            continue
        for key, want in fields.items():
            got = read.get(key, MISSING)
            row(got == want and got is not MISSING, f"override {phase} {key}: {show(got)}, expected {show(want)}")

# paneOverride: New Tab's first key set to Ctrl+Shift+K through Settings > Keyboard Shortcuts, then reset there.
pane = probe.get("paneOverride", MISSING)
if not isinstance(pane, dict):
    row(False, f"paneOverride: an object: {show(pane)}")
else:
    for key, want in (("combo", "Ctrl+Shift+K"), ("opened", True), ("recorded", True)):
        got = pane.get(key, MISSING)
        row(got == want and got is not MISSING, f"paneOverride {key}: {show(got)}, expected {show(want)}")
    wants = {
        "afterSet": {"display": "Ctrl+Shift+K", "menuText": "Ctrl+Shift+K", "paneText": "Ctrl+Shift+K",
                     "resetShown": True},
        "afterReset": {"display": "Ctrl+T", "menuText": "Ctrl+T", "paneText": "Ctrl+T", "resetShown": False},
    }
    for phase, fields in wants.items():
        read = pane.get(phase, MISSING)
        if not isinstance(read, dict):
            row(False, f"paneOverride {phase}: an object: {show(read)}")
            continue
        for key, want in fields.items():
            got = read.get(key, MISSING)
            row(got == want and got is not MISSING, f"paneOverride {phase} {key}: {show(got)}, expected {show(want)}")

# conflict: Ctrl+C refused (reserved), Ctrl+O reported as Open's, for New Tab.
conflict = probe.get("conflict", MISSING)
if not isinstance(conflict, dict):
    row(False, f"conflict: an object: {show(conflict)}")
else:
    refusal = conflict.get("reservedRefusal", MISSING)
    row(conflict.get("reserved") == "Ctrl+C" and isinstance(refusal, str) and refusal.strip() != "",
        f"conflict {show(conflict.get('reserved', MISSING))} refused: {show(refusal)}")
    got = conflict.get("conflictWith", MISSING)
    row(conflict.get("conflict") == "Ctrl+O" and got == "open",
        f"conflict {show(conflict.get('conflict', MISSING))} collides with {show(got)}, expected \"open\"")

# executed: Ctrl+Tab (tab 0 -> 1), Ctrl+1 (tab 1 -> 0), View > Stacked Layout (preset -> stacked).
runs = {}
for r in section("executed"):
    if isinstance(r.get("name"), str) and r["name"] not in runs:
        runs[r["name"]] = r
    else:
        row(False, f"executed {show(r.get('name', MISSING))}: an unexpected or repeated row")
for name_, resolved, before, after in (("Ctrl+Tab", "nextTab", "0", "1"), ("Ctrl+1", "tab1", "1", "0")):
    r = runs.pop(name_, None) or {}
    got = (r.get("resolved", MISSING), r.get("before", MISSING), r.get("after", MISSING))
    row(got == (resolved, before, after),
        f"executed {name_}: resolved {show(got[0])}, tab {show(got[1])} -> {show(got[2])}; expected {resolved}, "
        f"{before} -> {after}")
r = runs.pop("layoutStacked", None) or {}
before, after = r.get("before", MISSING), r.get("after", MISSING)
row(after == "stacked" and isinstance(before, str) and before != "stacked",
    f"executed layoutStacked: preset {show(before)} -> {show(after)}; expected another -> stacked")
for extra in runs:
    row(False, f"executed {v(extra, 40)}: an unexpected row")

steps = probe.get("steps")
print("INFO  steps: " + (", ".join(v(s, 30) for s in steps) if isinstance(steps, list) else "missing"))
print("check-shortcuts: FAIL" if failed else "check-shortcuts: PASS")
sys.exit(1 if failed else 0)
PY
}

check_prefs_live() {
  [ $# -eq 1 ] || usage
  [ -d "$1" ] || die "no such folder: $1"
  python3 -I - "$1" <<'PY'
import json
import os
import re
import sys

folder = sys.argv[1]
MISSING = object()
failed = False


def v(value, limit=300):
    """A VM value as printed (null for none): control characters blanked, at most <limit> characters."""
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def show(value):
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return v(value, 80) if isinstance(value, str) else type(value).__name__


def row(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed |= not ok


name = "prefs-live.json"
path = next((p for p in (os.path.join(folder, name), os.path.join(folder, "Probes", name),
                         os.path.join(folder, "Probes\\" + name)) if os.path.isfile(p)), None)
probe = None
if path is not None:
    try:
        with open(path, encoding="utf-8-sig") as f:
            probe = json.load(f)
    except (OSError, ValueError):
        probe = None
if not isinstance(probe, dict):
    print(f"FAIL  {v(folder)} holds a readable {name} object (or Probes/{name})")
    print("check-prefs-live: FAIL")
    sys.exit(1)

refused = probe.get("refused", MISSING)
row(refused is False, f"not refused: {show(refused)} {v(probe.get('refusal')) if refused is True else ''}".rstrip())
if refused is True:
    print("check-prefs-live: FAIL")
    sys.exit(1)
verdict, step = probe.get("ok", MISSING), probe.get("failedStep")
row(verdict is True and step is None,
    f"runner verdict ok true, failedStep null: ok {show(verdict)}, failedStep {v(step)}, error {v(probe.get('error'))}")
asked, applied = probe.get("keysAsked", MISSING), probe.get("keysApplied", MISSING)
asked_ok = isinstance(asked, list) and len(asked) > 0 and all(isinstance(k, str) for k in asked)
row(asked_ok, f"keysAsked non-empty: {', '.join(v(k, 40) for k in asked) if isinstance(asked, list) else show(asked)}")
applied_ok = asked_ok and isinstance(applied, list) and all(k in applied for k in asked)
row(applied_ok,
    f"every asked key applied: {', '.join(v(k, 40) for k in applied) if isinstance(applied, list) else show(applied)}")
asked_values, before, observed = probe.get("asked", MISSING), probe.get("before", MISSING), probe.get("observed", MISSING)
row(isinstance(asked_values, dict) and isinstance(before, dict) and isinstance(observed, dict),
    f"asked, before and observed recorded: asked {show(asked_values)}, before {show(before)}, observed {show(observed)}")
asked_values, before, observed = (d if isinstance(d, dict) else {} for d in (asked_values, before, observed))
for key in asked if asked_ok else []:
    want, was, got = asked_values.get(key, MISSING), before.get(key, MISSING), observed.get(key, MISSING)
    row(isinstance(want, str) and isinstance(was, str) and was != want,
        f"{v(key, 40)} changed live: before {show(was)}, asked {show(want)}")
    row(isinstance(want, str) and isinstance(got, str) and got == want,
        f"{v(key, 40)} observed as asked: asked {show(want)}, observed {show(got)}")
    if key == "textSize" and isinstance(want, str):
        fonts, heights = {"small": 12, "regular": 13, "large": 15}, {"small": 26, "regular": 26, "large": 28}
        font, height = probe.get("graphFontSize", MISSING), probe.get("fileRowHeight")
        number = lambda x: isinstance(x, (int, float)) and not isinstance(x, bool)
        row(number(font) and font == fonts.get(want), f"textSize graph font {fonts.get(want)}: {show(font)}")
        if height is not None:
            row(number(height) and height == heights.get(want), f"textSize file row height {heights.get(want)}: {show(height)}")
exception = probe.get("exception", MISSING)
row(exception is None or exception is MISSING, f"no exception: {show(exception)}")
grew = probe.get("crashLogGrew", MISSING)
row(grew is False, f"crashLogGrew false: {show(grew)}")
print(f"INFO  wipShown: {show(probe.get('wipShown', MISSING))}, cardBorderAlpha: {show(probe.get('cardBorderAlpha', MISSING))}")
steps = probe.get("steps")
print("INFO  steps: " + (", ".join(v(s, 30) for s in steps) if isinstance(steps, list) else "missing"))
print("check-prefs-live: FAIL" if failed else "check-prefs-live: PASS")
sys.exit(1 if failed else 0)
PY
}

check_settings() {
  [ $# -eq 1 ] || usage
  [ -d "$1" ] || die "no such folder: $1"
  python3 -I - "$1" <<'PY'
import json
import os
import re
import sys

folder = sys.argv[1]
MISSING = object()
failed = False


def v(value, limit=300):
    """A VM value as printed (null for none): control characters blanked, at most <limit> characters."""
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def show(value):
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return v(value, 80) if isinstance(value, str) else type(value).__name__


def row(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed |= not ok


name = "settings-reveal.json"
path = next((p for p in (os.path.join(folder, name), os.path.join(folder, "Probes", name),
                         os.path.join(folder, "Probes\\" + name)) if os.path.isfile(p)), None)
probe = None
if path is not None:
    try:
        with open(path, encoding="utf-8-sig") as f:
            probe = json.load(f)
    except (OSError, ValueError):
        probe = None
if not isinstance(probe, dict):
    print(f"FAIL  {v(folder)} holds a readable {name} object (or Probes/{name})")
    print("check-settings: FAIL")
    sys.exit(1)

refused = probe.get("refused", MISSING)
row(refused is False, f"not refused: {show(refused)} {v(probe.get('refusal')) if refused is True else ''}".rstrip())
if refused is True:
    print("check-settings: FAIL")
    sys.exit(1)
verdict, step = probe.get("ok", MISSING), probe.get("failedStep")
row(verdict is True and step is None,
    f"runner verdict ok true, failedStep null: ok {show(verdict)}, failedStep {v(step)}, error {v(probe.get('error'))}")
rows = probe.get("rows", MISSING)
rows = rows if isinstance(rows, list) else []
rows = [r for r in rows if isinstance(r, dict)]
total = probe.get("total", MISSING)
row(isinstance(total, int) and not isinstance(total, bool) and total >= 1 and total == len(rows),
    f"total >= 1 and equal to the rows listed: total {show(total)}, rows {len(rows)}")


def label(r):
    return f"{v(r.get('pane'), 20)}/{v(r.get('rowId'), 50)}"


number = lambda x: isinstance(x, (int, float)) and not isinstance(x, bool)
hidden = [r for r in rows if r.get("tagged") is True and r.get("shown") is False and number(r.get("paneMs"))
          and number(r.get("revealMs")) and r.get("level") in ("group", "pane")]
derived = {
    "missing": [r for r in rows if r.get("tagged") is not True],
    "notListed": [r for r in rows if r.get("listed") is not True],
    "notSwitched": [r for r in rows if r.get("listed") is True and r.get("switchedInCall") is not True],
    "notInView": [r for r in rows if r.get("shown") is True and r.get("inView") is not True],
    "notRevealed": [r for r in rows if r.get("listed") is True and not any(r is h for h in hidden)
                    and not (number(r.get("paneMs")) and number(r.get("revealMs")) and r.get("level") == "row")],
}
for key, bad in derived.items():
    count = probe.get(key, MISSING)
    row(isinstance(count, int) and not isinstance(count, bool) and count == 0 and len(bad) == 0,
        f"{key} 0: probe {show(count)}, rows {len(bad)}" + (f" ({', '.join(label(r) for r in bad[:20])})" if bad else ""))
print(f"INFO  noRowId: {show(probe.get('noRowId', MISSING))}")
print(f"INFO  hidden: {show(probe.get('hidden', MISSING))}" + (f" ({', '.join(label(r) for r in hidden)})" if hidden else ""))
print(f"INFO  maxPaneMs: {show(probe.get('maxPaneMs', MISSING))}, maxRevealMs: {show(probe.get('maxRevealMs', MISSING))}")
slowest = sorted((r for r in rows if number(r.get("revealMs"))), key=lambda r: -r["revealMs"])[:5]
print("INFO  slowest reveals: " + ", ".join(f"{label(r)} {r['revealMs']} ms ({v(r.get('level'), 10)})" for r in slowest))
for r in rows:
    print(f"INFO  {label(r)}: listed {show(r.get('listed', MISSING))}, switched {show(r.get('switchedInCall', MISSING))}, "
          f"paneMs {show(r.get('paneMs', MISSING))}, revealMs {show(r.get('revealMs', MISSING))}, "
          f"level {show(r.get('level', MISSING))}, tagged {show(r.get('tagged', MISSING))}, "
          f"shown {show(r.get('shown', MISSING))}, inView {show(r.get('inView', MISSING))}")
steps = probe.get("steps")
print("INFO  steps: " + (", ".join(v(s, 30) for s in steps) if isinstance(steps, list) else "missing"))
print("check-settings: FAIL" if failed else "check-settings: PASS")
sys.exit(1 if failed else 0)
PY
}

check_palette() {
  [ $# -eq 1 ] || usage
  [ -d "$1" ] || die "no such folder: $1"
  python3 -I - "$1" <<'PY'
import json
import os
import re
import sys

folder = sys.argv[1]
MISSING = object()
LIMIT_MS = 100
TYPED = {"type": "checkout b0123", "file-search": "mod12 file07", "file-filter": "mod12 file07"}
failed = False


def drawn(title, type_name):
    """Rows drawn as rows: a first row title drawn (not a type name), no row drawn as its item's type name."""
    return (isinstance(title, str) and title.strip() != "" and "PaletteItem {" not in title
            and "Histq.App." not in title and type_name is False)


def v(value, limit=300):
    """A VM value as printed (null for none): control characters blanked, at most <limit> characters."""
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def show(value):
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return v(value, 80) if isinstance(value, str) else type(value).__name__


def row(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed |= not ok


number = lambda x: isinstance(x, (int, float)) and not isinstance(x, bool)
count = lambda x: isinstance(x, int) and not isinstance(x, bool)

found = []
for case in ("open", "type", "file-search", "file-filter"):
    name = f"palette-{case}.json"
    for p in (os.path.join(folder, name), os.path.join(folder, "Probes", name), os.path.join(folder, "Probes\\" + name)):
        if os.path.isfile(p):
            found.append((case, p))
            break
if len(found) != 1:
    print(f"FAIL  {v(folder)} holds exactly one palette-<case>.json (or under Probes/): found {len(found)}")
    print("check-palette: FAIL")
    sys.exit(1)
case, path = found[0]
probe = None
try:
    with open(path, encoding="utf-8-sig") as f:
        probe = json.load(f)
except (OSError, ValueError):
    probe = None
if not isinstance(probe, dict):
    print(f"FAIL  palette-{case}.json is a readable JSON object")
    print("check-palette: FAIL")
    sys.exit(1)

row(probe.get("case") == case, f"case {case}: probe {show(probe.get('case', MISSING))}")
refused = probe.get("refused", MISSING)
row(refused is False, f"not refused: {show(refused)} {v(probe.get('refusal')) if refused is True else ''}".rstrip())
if refused is True:
    print("check-palette: FAIL")
    sys.exit(1)
verdict, step = probe.get("ok", MISSING), probe.get("failedStep")
row(verdict is True and step is None,
    f"runner verdict ok true, failedStep null: ok {show(verdict)}, failedStep {v(step)}, error {v(probe.get('error'))}")

opens = probe.get("opens", MISSING)
opens = [o for o in opens if isinstance(o, dict)] if isinstance(opens, list) else []
for o in opens:
    print(f"INFO  opening {show(o.get('round', MISSING))}: callMs {show(o.get('callMs', MISSING))}, "
          f"realizedFrame {show(o.get('realizedFrame', MISSING))}, realizedMs {show(o.get('realizedMs', MISSING))}, "
          f"rows {show(o.get('rows', MISSING))}, maxGapMs {show(o.get('maxGapMs', MISSING))}, "
          f"frames {show(o.get('frames', MISSING))}")
if case in ("open", "type"):
    row(len(opens) >= 1, f"at least one opening: {len(opens)}")
    late = [o for o in opens if not (count(o.get("rows")) and o["rows"] >= 1
                                     and count(o.get("realizedFrame")) and o["realizedFrame"] <= 1)]
    row(len(opens) >= 1 and not late,
        "rows realized in the opening frame (rows >= 1, realizedFrame 0 or 1): "
        + ("all" if not late else ", ".join(f"opening {show(o.get('round'))} frame {show(o.get('realizedFrame', MISSING))}"
                                            f" rows {show(o.get('rows', MISSING))}" for o in late)))
    undrawn = [o for o in opens if not drawn(o.get("firstRowTitle"), o.get("typeNameShown"))]
    row(len(opens) >= 1 and not undrawn,
        "each opening draws its rows (firstRowTitle set, typeNameShown false): "
        + ("all" if not undrawn else ", ".join(f"opening {show(o.get('round'))} title "
                                               f"{show(o.get('firstRowTitle', MISSING))} typeNameShown "
                                               f"{show(o.get('typeNameShown', MISSING))}" for o in undrawn)))
    if case == "type":
        snapshot, branches = probe.get("snapshotRows", MISSING), probe.get("branches", MISSING)
        need = max(branches, 500) if count(branches) else 500
        row(count(snapshot) and snapshot >= need,
            f"snapshot rows >= max(branches, 500) ({need}): rows {show(snapshot)}, branches {show(branches)}")
        print(f"INFO  snapshot ms {show(probe.get('snapshotMs', MISSING))}")
else:
    if case == "file-search":
        print(f"INFO  placeholder placed in the opening's call (shown once something is typed): "
              f"{show(probe.get('placeholderPlacedInCall', MISSING))}")
    files = probe.get("files", MISSING)
    row(count(files) and files >= 1, f"files >= 1: {show(files)}")
    if case == "file-search":
        print(f"INFO  file load ms: {show(probe.get('fileLoadMs', MISSING))}")

if case in TYPED:
    keys = probe.get("keys", MISSING)
    keys = [k for k in keys if isinstance(k, dict)] if isinstance(keys, list) else []
    want = len(TYPED[case])
    row(len(keys) == want and [k.get("typed") for k in keys] == list(range(1, want + 1)),
        f"one key per character of the fixed text ({want}): {len(keys)}")
    stale = [k for k in keys if k.get("fresh") is not True]
    row(len(keys) > 0 and not stale,
        "every key's rank in: " + ("all" if not stale else ", ".join(show(k.get("typed")) for k in stale)))
    last = keys[-1].get("rows", MISSING) if keys else MISSING
    row(count(last) and last >= 1, f"the last key's rank has rows >= 1: {show(last)}")
    gaps = [k.get("maxGapMs") for k in keys]
    derived = max(gaps) if gaps and all(number(g) for g in gaps) else None
    reported = probe.get("maxKeyGapMs", MISSING)
    row(derived is not None and number(reported) and abs(reported - derived) < 0.05,
        f"maxKeyGapMs matches the keys: probe {show(reported)}, keys {show(derived)}")
    row(derived is not None and derived < LIMIT_MS,
        f"no driven UI-thread hold >= {LIMIT_MS} ms while typing: max frame gap {show(derived)} ms")
    title, type_name = probe.get("firstRowTitle", MISSING), probe.get("typeNameShown", MISSING)
    row(drawn(title, type_name), f"the typed rows are drawn as rows (firstRowTitle set, typeNameShown false): title "
                                 f"{show(title)}, typeNameShown {show(type_name)}")
    for k in keys:
        print(f"INFO  key {show(k.get('typed', MISSING))}: callMs {show(k.get('callMs', MISSING))}, "
              f"rankMs {show(k.get('rankMs', MISSING))}, rows {show(k.get('rows', MISSING))}, "
              f"maxGapMs {show(k.get('maxGapMs', MISSING))}, frames {show(k.get('frames', MISSING))}")
steps = probe.get("steps")
print("INFO  steps: " + (", ".join(v(s, 30) for s in steps) if isinstance(steps, list) else "missing"))
print("check-palette: FAIL" if failed else "check-palette: PASS")
sys.exit(1 if failed else 0)
PY
}

check_diff() {
  [ $# -eq 1 ] || usage
  [ -d "$1" ] || die "no such folder: $1"
  python3 -I - "$1" <<'PY'
import json
import os
import re
import sys

folder = sys.argv[1]
MISSING = object()
GAP_MS = 100
TOLERANCE = 1.0
failed = False


def v(value, limit=300):
    """A VM value as printed (null for none): control characters blanked, at most <limit> characters."""
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def show(value):
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    if isinstance(value, dict):
        return "{" + ", ".join(f"{k} {show(x)}" for k, x in value.items()) + "}"
    return v(value, 80) if isinstance(value, str) else type(value).__name__


def row(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed |= not ok


number = lambda x: isinstance(x, (int, float)) and not isinstance(x, bool)
count = lambda x: isinstance(x, int) and not isinstance(x, bool)
place = lambda x: isinstance(x, dict) and count(x.get("row")) and number(x.get("top")) and number(x.get("offset"))
field = lambda x, key: x.get(key) if isinstance(x, dict) else MISSING

found = []
for case in ("reload", "new-file", "comment-box", "nonascii-10k"):
    name = f"diff-{case}.json"
    for p in (os.path.join(folder, name), os.path.join(folder, "Probes", name), os.path.join(folder, "Probes\\" + name)):
        if os.path.isfile(p):
            found.append((case, p))
            break
if len(found) != 1:
    print(f"FAIL  {v(folder)} holds exactly one diff-<case>.json (or under Probes/): found {len(found)}")
    print("check-diff: FAIL")
    sys.exit(1)
case, path = found[0]
probe = None
try:
    with open(path, encoding="utf-8-sig") as f:
        probe = json.load(f)
except (OSError, ValueError):
    probe = None
if not isinstance(probe, dict):
    print(f"FAIL  diff-{case}.json is a readable JSON object")
    print("check-diff: FAIL")
    sys.exit(1)

row(probe.get("case") == case, f"case {case}: probe {show(probe.get('case', MISSING))}")
refused = probe.get("refused", MISSING)
row(refused is False, f"not refused: {show(refused)} {v(probe.get('refusal')) if refused is True else ''}".rstrip())
if refused is True:
    print("check-diff: FAIL")
    sys.exit(1)
verdict, step = probe.get("ok", MISSING), probe.get("failedStep")
row(verdict is True and step is None,
    f"runner verdict ok true, failedStep null: ok {show(verdict)}, failedStep {v(step)}, error {v(probe.get('error'))}")
text = probe.get("firstDrawnText", MISSING)
row(isinstance(text, str) and text.strip() != "", f"rows drawn after the action (firstDrawnText set): {show(text)}")

before, after = probe.get("before", MISSING), probe.get("after", MISSING)
print(f"INFO  mode {show(probe.get('mode', MISSING))}, wraps {show(probe.get('wraps', MISSING))}, "
      f"rows {show(probe.get('rows', MISSING))}, before {show(before)}, after {show(after)}")
if case == "reload":
    row(place(before) and before["offset"] > 0, f"scrolled before the reload (before.offset > 0): {show(before)}")
    row(probe.get("reloaded") is True, f"read again quietly (reloaded true): {show(probe.get('reloaded', MISSING))}")
    row(place(before) and place(after) and before["row"] == after["row"],
        f"the same top row across the reload: before {show(field(before, 'row'))}, after {show(field(after, 'row'))}")
    row(place(before) and place(after) and abs(before["top"] - after["top"]) <= TOLERANCE,
        f"its top within {TOLERANCE:g} epx: before {show(field(before, 'top'))}, after {show(field(after, 'top'))}")
elif case == "new-file":
    row(place(before) and before["offset"] > 0, f"the first file scrolled (before.offset > 0): {show(before)}")
    rows, shown = probe.get("rows", MISSING), probe.get("viewportRows", MISSING)
    row(count(rows) and count(shown) and rows > shown,
        f"the other file is longer than the viewport (rows > viewportRows): rows {show(rows)}, viewportRows {show(shown)}")
    row(place(after) and after["row"] == 0 and abs(after["offset"]) < 0.5,
        f"the other file opens at its top (row 0, offset 0): {show(after)}")
elif case == "comment-box":
    row(place(before) and before["offset"] > 0, f"scrolled before the box opened (before.offset > 0): {show(before)}")
    box = probe.get("boxRow", MISSING)
    row(probe.get("boxOpened") is True, f"the box opened under the first line: {show(probe.get('boxOpened', MISSING))}")
    row(count(box) and place(before) and box >= before["row"],
        f"the box at or below the top row (boxRow >= before.row): boxRow {show(box)}")
    tops = probe.get("rowTops", MISSING)
    tops = [t for t in tops if isinstance(t, dict)] if isinstance(tops, list) else []
    moved = [t for t in tops if not (number(t.get("before")) and number(t.get("after"))
                                     and abs(t["before"] - t["after"]) <= TOLERANCE)]
    detail = "none recorded" if not tops else "all" if not moved else ", ".join(
        f"row {show(t.get('row'))} {show(t.get('before'))} -> {show(t.get('after'))}" for t in moved)
    row(len(tops) >= 1 and not moved,
        f"the rows above the box kept their place (within {TOLERANCE:g} epx, {len(tops)} rows): {detail}")
    row(place(before) and place(after) and before["row"] == after["row"]
        and abs(before["offset"] - after["offset"]) <= TOLERANCE,
        f"the top row and the offset kept: before {show(before)}, after {show(after)}")
    print(f"INFO  box bottom {show(probe.get('boxBottom', MISSING))} epx in lines held to "
          f"{show(probe.get('heldHeight', MISSING))} epx (a box past the bottom scrolls into view, which moves the rows)")
else:
    wraps, rows = probe.get("wraps", MISSING), probe.get("rows", MISSING)
    row(wraps is True, f"Wrap Lines on: {show(wraps)}")
    row(count(rows) and rows >= 10000, f"rows >= 10,000: {show(rows)}")
    for key in ("wrappedRows", "guessedTexts", "measuredTexts"):
        value = probe.get(key, MISSING)
        row(count(value) and value > 0, f"{key} > 0: {show(value)}")
    gap = probe.get("maxGapMs", MISSING)
    row(number(gap) and gap < GAP_MS, f"no UI frame gap of {GAP_MS} ms or more while measuring: maxGapMs {show(gap)}")
    print(f"INFO  shownMs {show(probe.get('shownMs', MISSING))}, measuredMs {show(probe.get('measuredMs', MISSING))}, "
          f"frames {show(probe.get('frames', MISSING))}")
steps = probe.get("steps")
print("INFO  steps: " + (", ".join(v(s, 30) for s in steps) if isinstance(steps, list) else "missing"))
print("check-diff: FAIL" if failed else "check-diff: PASS")
sys.exit(1 if failed else 0)
PY
}

check_graph() {
  [ $# -eq 1 ] || [ $# -eq 3 ] || usage
  local worktree=""
  if [ $# -eq 3 ]; then
    [ "$2" = --worktree ] && [ -n "$3" ] || usage
    worktree="$3"
  fi
  [ -d "$1" ] || die "no such folder: $1"
  python3 -I - "$1" "$worktree" <<'PY'
import json
import os
import re
import sys

folder, worktree = sys.argv[1], sys.argv[2]
MISSING = object()
MODES = ["Fast-forward if possible", "Fast-forward only", "Always create a merge commit (no fast-forward)"]
# The Mac's rule (RepoMenus.drop at d4ecc67), per pair: ("merge"|"rebase"|"ff", title) in order, then the pull request
# entry; None: no menu at all.
EXPECTED = {
    "local:feature>local:main": [("merge", "Merge feature into main"), ("rebase", "Rebase feature onto main"),
                                 ("ff", "Fast-forward main to feature")],
    "local:main>local:ff-target": [("merge", "Merge main into ff-target"), ("rebase", "Rebase main onto ff-target"),
                                   ("ff", "Fast-forward ff-target to main")],
    "remote:origin/feature>local:feature": [("merge", "Merge origin/feature into feature"),
                                            ("ff", "Fast-forward feature to origin/feature")],
    "local:feature>remote:origin/main": [("rebase", "Rebase feature onto origin/main")],
    "remote:origin/feature>remote:origin/main": [],
    "local:main>local:main": None,
    "tag:pick-stops>local:main": None,
    "local:qa-no-such-branch>local:main": None,
}
WORKTREE_PAIR = "local:main>local:ff-target"
failed = False


def v(value, limit=300):
    """A VM value as printed (null for none): control characters blanked, at most <limit> characters."""
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def show(value):
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    if isinstance(value, list):
        return "[" + ", ".join(show(x) for x in value) + "]"
    return v(value, 80) if isinstance(value, str) else type(value).__name__


def row(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed |= not ok


found = []
for p in (os.path.join(folder, "graph-drop.json"), os.path.join(folder, "Probes", "graph-drop.json"),
          os.path.join(folder, "Probes\\graph-drop.json")):
    if os.path.isfile(p):
        found.append(p)
        break
probe = None
if found:
    try:
        with open(found[0], encoding="utf-8-sig") as f:
            probe = json.load(f)
    except (OSError, ValueError):
        probe = None
if not isinstance(probe, dict):
    print(f"FAIL  {v(folder)} holds a readable graph-drop.json object (or under Probes/)")
    print("check-graph: FAIL")
    sys.exit(1)

row(probe.get("case") == "drop", f"case drop: probe {show(probe.get('case', MISSING))}")
refused = probe.get("refused", MISSING)
row(refused is False, f"not refused: {show(refused)} {v(probe.get('refusal')) if refused is True else ''}".rstrip())
if refused is True:
    print("check-graph: FAIL")
    sys.exit(1)
verdict, step = probe.get("ok", MISSING), probe.get("failedStep")
row(verdict is True and step is None,
    f"runner verdict ok true, failedStep null: ok {show(verdict)}, failedStep {v(step)}, error {v(probe.get('error'))}")
row(probe.get("current") == "main", f"the checked-out branch is main: {show(probe.get('current', MISSING))}")
trees = probe.get("worktrees", MISSING)
print(f"INFO  other worktrees: {show(trees)}")
if worktree:
    row(isinstance(trees, list) and worktree in trees, f"the probe lists the worktree {v(worktree)}: {show(trees)}")

drops = probe.get("drops", MISSING)
drops = drops if isinstance(drops, list) else []
by_pair = {}
for drop in drops:
    pair = drop.get("pair") if isinstance(drop, dict) else None
    if isinstance(pair, str):
        by_pair.setdefault(pair, []).append(drop)
extra = sorted(set(by_pair) - set(EXPECTED))
twice = sorted(p for p, d in by_pair.items() if len(d) > 1)
row(not extra and not twice and len(drops) == len(by_pair),
    f"no other or repeated pair: other {show(extra)}, repeated {show(twice)}")

for pair, expected in EXPECTED.items():
    got = by_pair.get(pair)
    if not got:
        row(False, f"{pair}: recorded")
        continue
    drop = got[0]
    menu, entries, separators = drop.get("menu", MISSING), drop.get("entries", MISSING), drop.get("separators", MISSING)
    entries = entries if isinstance(entries, list) else MISSING
    if expected is None:
        row(menu is False and entries == [] and separators == 0,
            f"{pair}: no menu: menu {show(menu)}, entries {0 if entries == [] else show(entries)}, separators {show(separators)}")
        continue
    if entries is MISSING or menu is not True:
        row(False, f"{pair}: a menu with entries: menu {show(menu)}, entries {show(entries)}")
        continue
    titles = [e.get("title") if isinstance(e, dict) else None for e in entries]
    want = [t for _, t in expected]
    row(len(entries) == len(expected) + 1 and titles[:len(expected)] == want,
        f"{pair}: entries {show(want)} then the pull request entry: got {show(titles)}")
    target = pair.split(">", 1)[1].split(":", 1)[1]
    pr = entries[-1] if entries and isinstance(entries[-1], dict) else {}
    title = pr.get("title")
    row(isinstance(title, str) and re.match(r"^(Create |Push \S+ and Create )", title) is not None
        and title.endswith(" into " + target + "\u2026") and isinstance(pr.get("enabled"), bool) and pr.get("items") is None,
        f"{pair}: the last entry is Create Pull Request into {target}: {show(title)} (enabled {show(pr.get('enabled', MISSING))})")
    row(separators == (1 if expected else 0),
        f"{pair}: {1 if expected else 0} separator before the pull request entry: {show(separators)}")
    in_worktree = worktree and pair == WORKTREE_PAIR
    for kind, name in expected:
        entry = next((e for e in entries if isinstance(e, dict) and e.get("title") == name), None)
        if entry is None:
            row(False, f"{pair}: {name} is an entry")
            continue
        tip = entry.get("itemToolTip") if kind == "merge" else entry.get("toolTip")
        if kind == "merge":
            items, states = entry.get("items"), entry.get("itemsEnabled")
            row(items == MODES and states == [True] * 3 and entry.get("enabled") is True,
                f"{pair}: {name} offers the three merge modes, enabled: {show(items)} {show(states)}")
        else:
            row(entry.get("enabled") is True and entry.get("items") is None,
                f"{pair}: {name} is an enabled item: enabled {show(entry.get('enabled', MISSING))}")
        if in_worktree and kind in ("merge", "ff"):
            row(tip == f"Runs in worktree {worktree}", f"{pair}: {name} runs in worktree {v(worktree)}: tooltip {show(tip)}")
        else:
            row(not (isinstance(tip, str) and tip.startswith("Runs in worktree")),
                f"{pair}: {name} runs here (no worktree tooltip): {show(tip)}")

steps = probe.get("steps")
print("INFO  steps: " + (", ".join(v(s, 30) for s in steps) if isinstance(steps, list) else "missing"))
print("check-graph: FAIL" if failed else "check-graph: PASS")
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
# none; refresh: git update-index -q --refresh in the fresh copy, whose index holds stale stat data, before timing) and
# the probe's flags as flag|value pairs (the first value is the spec its JSON must record). Checks: tool:<ms>
# (check-tool), reflog, author, focus, recolour:<ms> (the median keyToColoursMs, as the phase 6 gate), save:<hex> (the
# saved file's exact bytes: crlf-bom.txt's with "Q" at the start of line 2, BOM, CRLF and no final newline kept),
# oprun (check-oprun), conflict:<ms> (check-conflict), longline:<ms> (check-longline with perf-longline-conflict.json
# beside the file) and conflict-long. The op runs are the phase 10, 12 and 13 runs that passed, minus "checkout other
# stash" (phase 12) and "rebase other;state;rebase other stash" (phase 13), whose undo is refused as on the Mac, plus
# op-run-resolve (M7 phase 1: a resolve's own undo and redo while the merge is stopped). The perf-conflict and
# perf-longline rows are M7 phase 3's hard gate 2 (14 ticks: every one changes Output, tick-all one side each).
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
op-run-resolve|ops|op-run.json|oprun|-|-HistqOpRun|state;merge conflict;state;resolve conflict.txt theirs;state;undo;state;redo;state
op-run-merge-revert|ops|op-run.json|oprun|-|-HistqOpRun|state;merge unmerged no-ff;state;undo;state;redo;state;revert HEAD 1;state;undo;state;redo;state
op-run-merge-ff-only|ops|op-run.json|oprun|-|-HistqOpRun|state;checkout ff-target;state;undo;state;redo;state;merge main ff-only;state;undo;state;redo;state
op-run-ff|ops|op-run.json|oprun|-|-HistqOpRun|state;ff feature origin/feature;state;ff ff-target main;state;checkout feature;state;undo;state;redo;state;merge origin/feature ff-only;state
op-run-pick-continue|ops|op-run.json|oprun|-|-HistqOpRun|state;pick pick-stops;state;resolve pick.txt theirs;continue;state;undo;state;redo;state
op-run-revert-continue|ops|op-run.json|oprun|-|-HistqOpRun|state;revert revert-stops;state;resolve revert.txt theirs;continue;state;undo;state;redo;state
op-run-pick-revert|ops|op-run.json|oprun|-|-HistqOpRun|state;pick unmerged~1;state;undo;state;redo;state;revert HEAD;state;undo;state;redo;state
op-run-rebase-stash|ops|op-run.json|oprun|-|-HistqOpRun|state;rebase unmerged stash;state;undo;state;redo;state
op-run-rebase-skip|ops|op-run.json|oprun|-|-HistqOpRun|state;discard app.txt;state;undo;state;redo;state;rebase conflict;state;skip;state;undo;state;redo;state
op-run-rebase-continue|ops|op-run.json|oprun|-|-HistqOpRun|state;discard app.txt;state;undo;state;redo;state;rebase conflict;state;resolve conflict.txt theirs;continue;state;undo;state;redo;state
perf-conflict|big-conflict|conflict-run.json|conflict:6|refresh|-HistqConflictRun|Sources/Conflict.swift:tick@0;tick@100;tick@199;state;untick@100;tick@0:b;tick@50;tick@150:b;untick@0;tick@120;untick@199;tick@10:b;tick@190;state;tick-all;tick-all:b;state
perf-longline|long-line|long-line.json|longline:12|refresh|-HistqLongLineRun|data/long.json
perf-longline-conflict|long-conflict|conflict-run.json|conflict-long|refresh|-HistqConflictRun|long.txt:state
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
  echo "  fx-big-1m, fx-deep-file, fx-big-file, fx-big-conflict, fx-long-line and fx-long-conflict .zip to"
  echo "  'Windows VM 2:C:\\HistqQA\\data'."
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
    if [ "$prep" = refresh ]; then
      # An unzipped copy's index holds stale stat data: refreshed before any timing (it exits 1 on an unmerged path,
      # which changes nothing here).
      printf "& 'C:\\\\Program Files\\\\Git\\\\cmd\\\\git.exe' -C %s\\\\%s update-index -q --refresh | Out-Null; " \
        "$root" "$fixture"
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
  echo "  resolve (journaled since M7): op-run-resolve"
  echo "  not run: am (patch files and git am are M6)"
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
elif kind == "conflict-long":
    # The long-conflict run that perf-longline times pane A of: it loaded the one region and shows it right.
    check_ok()
    steps = probe.get("steps") or []
    check(bool(steps) and all(s.get("ok") is True for s in steps), f"every step ok: {[s.get('step') for s in steps]}")
    check(probe.get("regions") == 1, f"1 conflict region: {json.dumps(probe.get('regions'))}")
    check(number(probe.get("mismatch")) == 0 and number(probe.get("loadMismatch")) == 0,
          f"mismatch 0: {json.dumps(probe.get('mismatch'))} (load {json.dumps(probe.get('loadMismatch'))})")
    length = number((probe.get("longRowLength") or {}).get("a"))
    check(length is not None and length >= 999_999, f"pane A's longest row is the 1 MB line: {length}")
    print(f"INFO  placeholderFrame: {probe.get('placeholderFrame')}  loadMs: {probe.get('loadMs')} (measurement only)")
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
    conflict:*) exit_m4_probe spec "$file" "$spec" && check_conflict "$file" "${check#conflict:}" ;;
    longline:*)
      exit_m4_probe spec "$file" "$spec" \
        && check_longline "$file" "$(dirname "$file")/perf-longline-conflict.json" "${check#longline:}" ;;
    conflict-long) exit_m4_probe spec "$file" "$spec" && exit_m4_probe conflict-long "$file" ;;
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
          and info.get("shownLinesWithUserinfo") == 0 and info.get("toastUserinfoShown") in (False, None)
          and info.get("copyUserinfoShown") in (False, None) and info.get("errorTextUserinfoShown") is False,
          f"a failing https://qa:<password>@ clone shows no userinfo: outcome {j(info.get('outcome'))}, raw lines with it"
          f" {j(info.get('rawLinesWithUserinfo'))}, shown {j(info.get('shownLinesWithUserinfo'))}, toast"
          f" {j(info.get('toastUserinfoShown'))}, copy {j(info.get('copyUserinfoShown'))}, error text"
          f" {j(info.get('errorTextUserinfoShown'))}, any {j(info.get('userinfoShown'))}")
    # M11 task 12.3: a failed clone keeps the form open with its error (the Mac's), no "Clone failed" toast.
    check(info.get("formKeptOpen") is True and info.get("inlineErrorShown") is True
          and info.get("failureToast") is not True and info.get("folderLeft") is False,
          f"the form kept open with its error, no failure toast, the folder removed: {j(info.get('formKeptOpen'))},"
          f" {j(info.get('inlineErrorShown'))}, {j(info.get('failureToast'))}, {j(info.get('folderLeft'))}")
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
    s = steps_by_id(["pull", "push", "push-rejected", "fetch", "push-lease", "push-new-branch", "push-hint",
                     "hint-pull"])
    pull, push, rejected, fetch, lease, first, hint, hint_pull = (
        s[i] for i in ("pull", "push", "push-rejected", "fetch", "push-lease", "push-new-branch", "push-hint",
                       "hint-pull"))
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
          and any(t.get("kind") == "Failure" and t.get("detail") and t.get("action") == "Pull" for t in toasts(rejected)),
          f"a rejected push: NonFastForward, its hint and Pull button, no prompt, the remote unchanged:"
          f" {j([e.get('kind') for e in items(rejected.get('errorKinds'))])},"
          f" actions {j([t.get('action') for t in toasts(rejected)])}")
    check(len(made2) >= 1 and d(fetch.get("after")).get("tracking") == made2[0],
          f"fetch: the tracking ref at the remote's commit: {v(d(fetch.get('after')).get('tracking'))}")
    check(len(made2) >= 2 and len(items(lease.get("prompts"))) == 1 and d(lease.get("after")).get("remote") == made2[1]
          and only_success(lease),
          f"push with lease after the offer: the remote at {v(made2[1] if len(made2) >= 2 else None)}:"
          f" {v(d(lease.get('after')).get('remote'))}")
    check(len(made2) >= 2 and d(first.get("before")).get("remote") is None
          and d(first.get("after")).get("remote") == made2[1] and bool(d(first.get("after")).get("upstream")),
          f"a new branch pushed with its upstream set: {v(d(first.get('after')).get('upstream'))}")
    # The push hint's Pull button (M8 task 19.2): a rejected push whose branch is not behind what the tab knows gets the
    # toast with Pull; pressing it pulls the checked-out branch up to the remote's commit and closes the card.
    made3 = (hint.get("made") or [None])[0]
    kept = d(hint.get("before")).get("branch")
    check(sha(made3) and d(hint.get("after")).get("remote") == made3 and sha(kept)
          and d(hint.get("after")).get("branch") == kept
          and any(e.get("kind") == "GitError.NonFastForward" for e in items(hint.get("errorKinds")))
          and not hint.get("prompts")
          and any(t.get("kind") == "Failure" and t.get("detail") and t.get("cardShown") is True
                  and t.get("action") == "Pull" for t in toasts(hint)),
          f"push-hint: rejected, no prompt, its card shown with Pull, the remote at {v(made3)}:"
          f" actions {j([t.get('action') for t in toasts(hint)])}")
    after = d(hint_pull.get("after"))
    check(sha(made3) and after.get("head") == made3 and after.get("branch") == made3 and after.get("tracking") == made3
          and only_success(hint_pull) and any(t.get("title") == "Pull" for t in toasts(hint_pull))
          and not hint_pull.get("prompts") and hint_pull.get("cardGone") is True
          and d(hint_pull.get("timing")).get("enabledAtClick") is True,
          f"hint-pull: the card's Pull pulled the branch to the remote's commit, the card closed: HEAD"
          f" {v(after.get('head'))}, cardGone {j(hint_pull.get('cardGone'))},"
          f" toast {j([t.get('title') for t in toasts(hint_pull)])}")
    for step_id in ("pull", "push", "push-rejected", "fetch", "push-lease", "push-hint", "hint-pull"):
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
    check(conflict.get("operation") == "Am" and str(conflict.get("bannerText") or "").startswith("Applying patch 1/1")
          and " onto " in str(conflict.get("bannerText") or "")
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

# check-sync <sync.json> <name>: exit-m6's sync checks on one -HistqSyncProbe output.
check_sync() {
  [ $# -eq 2 ] || usage
  [ -f "$1" ] || die "no such file: $1"
  if exit_m6_probe sync "$1" "$2"; then
    echo "check-sync: PASS"
  else
    echo "check-sync: FAIL"
    return 1
  fi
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

# The M7 exit run (phase 8). Every spec below is one that passed in the VM in M7 phases 1-7 (each phase file's
# ## Results), on the same fixtures. One generated PowerShell runner (exit-m7-script, copied to
# C:\HistqQA\data\m7x-run.ps1) holds every run, so a VM line is only "-File <runner> -Run <RUN> -Name <name>": no spec
# crosses a command line (PowerShell 5 mangles quotes passed on), and no line is long.
m7_runner='C:\HistqQA\data\m7x-run.ps1'
m7_results='C:\HistqQA\m7-exit\results'
# The QA seed's profile for the op-runs (an identity for the commit and stash steps; every key Profile.cs requires,
# "ssh" too, or the profile library fails to load).
m7_profile_id='5d2f8b1e-3c4a-4e6f-9a7b-8c9d0e1f2a34'

# exit_m4_row <name>: exit-m4's run <name>, as exit_m4_runs lists it (a missing one is a bug here).
exit_m4_row() {
  local row
  row="$(exit_m4_runs | grep -m1 "^$1|")" || die "exit-m4 has no run '$1'"
  printf '%s\n' "$row"
}

# The M7 exit run's probe runs in VM order, fields split at "|" as exit_m4_runs: the result's name
# (<results-dir>/<name>.json), the fixture (C:\HistqQA\data\fx-<fixture>.zip, its folder <fixture>), the file copied
# from <stateDir>\Probes, the check, the prep (see the runner: - and refresh nothing more, mergetool the qa tool in
# .git/config, profile the QA seed: auto-fetch off and profile QA M7) and the probe's flags as flag|value pairs (the
# first value is the spec its JSON records). Checks: oprun (check-oprun), oprun-selection (check-oprun --selection),
# writes[:<chooser>] (check-conflict-writes), rebase (check-rebase), activity (check-activity) and exit-m4's own
# (conflict:6, longline:12, conflict-long, tool:<ms>, recolour:<ms>).
exit_m7_runs() {
  exit_m4_row op-run-resolve
  cat <<'RUNS'
op-run-rebase-i|ops|op-run.json|oprun|-|-HistqOpRun|state;rebase-i HEAD~2 pick,squash,reword=qa_reword;state;undo;state;redo;state
op-run-merge-tool|ops|op-run.json|oprun|mergetool|-HistqOpRun|state;merge conflict;state;merge-tool conflict.txt qa;state
conflict-lf-save|conflicts|conflict-run.json|writes|-|-HistqConflictRun|lf.txt:tick@0;tick@1:b;state;save
conflict-crlf-save|conflicts|conflict-run.json|writes|-|-HistqConflictRun|crlf.txt:tick@0:b;state;save
conflict-chunks|conflicts|conflict-run.json|writes|-|-HistqConflictRun|lf.txt:tick@0;chunks
conflict-binary|conflicts|conflict-run.json|writes:binary|-|-HistqConflictRun|image.bin:state;take:a
conflict-modify-delete-keep|conflicts|conflict-run.json|writes:modify-delete|-|-HistqConflictRun|deleted.txt:state;keep
conflict-modify-delete-delete|conflicts|conflict-run.json|writes:modify-delete|-|-HistqConflictRun|deleted.txt:state;delete
conflict-merge-tool|conflicts|conflict-run.json|writes|-|-HistqConflictRun|lf.txt:state;mergetool:qa
conflict-too-large|conflicts|conflict-run.json|writes:too-large|-|-HistqConflictRun|big.txt:state;take:a
conflict-leave-dont|conflicts|conflict-run.json|writes|-|-HistqConflictRun|lf.txt:tick@0;leave:dont
conflict-leave-save|conflicts|conflict-run.json|writes|-|-HistqConflictRun|lf.txt:tick@0;tick@1;leave:save
conflict-leave-cancel|conflicts|conflict-run.json|writes|-|-HistqConflictRun|lf.txt:tick@0;leave:cancel
rebase-run|ops|rebase-run.json|rebase|-|-HistqRebaseRun|HEAD~3:order=1,0,2,3;reword=QA_reworded,pick,pick,squash
selection-commit|ops|op-run.json|oprun-selection|profile|-HistqOpRun|state;stage app.txt;commit;state
selection-stash|ops|op-run.json|oprun-selection|profile|-HistqOpRun|state;stash-save;state;stash-pop;state
activity|ops|activity-log.json|activity|profile|-HistqOpRun|branch-create qa-activity;checkout https://qa:qa-secret@example.invalid/x|-HistqOpenActivityLog|YES
RUNS
  local name
  for name in perf-conflict perf-longline perf-longline-conflict tool-history tool-blame editor-recolour; do
    exit_m4_row "$name"
  done
}

# The real-click sessions (no probe: the window stays up until it is closed), each the session that passed in its
# phase, fields name|fixture|prep: click-patch (phase 4: fx-ops with conflict.diff, main...conflict, beside it),
# click-conflicts (phase 4: fx-conflicts, its merge stopped on six paths, the qa tool in its config), click-rebase
# (phase 5: a plain fx-ops copy), click-submodule (phase 6: fx-ops with a local submodule sub moved by a commit plus an
# unstaged move, auto-fetch off and profile QA M7) and click-worktree (phase 7: fx-ops with the linked worktree ops-w2
# on a new branch qa-wt from ff-target, auto-fetch off).
exit_m7_clicks() {
  cat <<'CLICKS'
click-patch|ops|patch
click-conflicts|conflicts|-
click-rebase|ops|-
click-submodule|ops|click-submodule
click-worktree|ops|worktree
CLICKS
}

# The fixtures every run needs (Setup checks each zip is there).
m7_fixtures='ops conflicts big-conflict long-line long-conflict big-1m deep-file big-file'

# The file names exit-m7 expects in its results folder, one per line: every run's <name>.json.
exit_m7_expected() {
  local name rest
  while IFS='|' read -r name rest; do
    [ -n "$name" ] && echo "$name.json"
  done < <(exit_m7_runs)
}

# ps_quote <text>: <text> as a PowerShell single-quoted string.
ps_quote() { printf "'%s'" "${1//\'/\'\'}"; }

# exit-m7-script: the runner, a PowerShell 5 script (ASCII), run in the VM as
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\HistqQA\data\m7x-run.ps1 -Run <RUN> -Name <name>
# <name> setup checks the fixtures and the build and empties C:\HistqQA\m7-exit and the m7-exit state folders; a run's
# name unzips a fresh fixture into C:\HistqQA\m7-exit\<name>, empties its state folder C:\HistqQA\state\m7-exit-<name>,
# does its prep, refreshes the index (an unzipped copy's stat data is stale), runs the build with -Wait (vm-install
# stops every running Histq first), copies its probe file to C:\HistqQA\m7-exit\results\<name>.json, prints any
# crash.log and the git processes left, and exits with Histq's code (1 when it wrote no probe file); a click session's
# name does the same up to the launch and waits until its window closes; cleanup lists what is left, stops any Histq,
# removes this run's folders, build, Downloads copies and the runner itself, prints sshd's state and du, then clean
# (exit 0) only when none of those is left, else not clean: <paths> (exit 1).
exit_m7_script() {
  [ $# -eq 0 ] || usage
  local name fixture probe check prep rest flags flag value first
  cat <<'HEAD'
# Generated by windows/scripts/qa-data.sh exit-m7-script: the M7 exit run (exit-m7-plan). Run with
# powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\HistqQA\data\m7x-run.ps1 -Run <RUN> -Name <name>
# -Run is digits only (a CI run id), so no value (*, ., ..) can widen a Remove-Item below.
param([Parameter(Mandatory = $true)][ValidatePattern('^[0-9]+$')][string]$Run, [Parameter(Mandatory = $true)][string]$Name)
$g = 'C:\Program Files\Git\cmd\git.exe'
$f = "$env:USERPROFILE\Downloads\Histq-win-$Run\$Run"
$results = 'C:\HistqQA\m7-exit\results'
function Du { '{0:N0} bytes in C:\HistqQA' -f (Get-ChildItem C:\HistqQA -Recurse -Force -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum }
$runs = @{
HEAD
  while IFS='|' read -r name fixture probe check prep rest <&3; do
    [ -n "$name" ] || continue
    printf '  %s = @{ Fixture = %s; Probe = %s; Prep = %s; Args = @(' "$(ps_quote "$name")" "$(ps_quote "$fixture")" \
      "$(ps_quote "$probe")" "$(ps_quote "$prep")"
    flags="$rest" first=1
    while [ -n "$flags" ]; do
      flag="${flags%%|*}"
      flags="${flags#*|}"
      value="${flags%%|*}"
      if [ "$value" = "$flags" ]; then flags=""; else flags="${flags#*|}"; fi
      [ "$first" = 1 ] || printf ', '
      printf '%s, %s' "$(ps_quote "$flag")" "$(ps_quote "$value")"
      first=0
    done
    printf ') }\n'
  done 3< <(exit_m7_runs)
  while IFS='|' read -r name fixture prep <&3; do
    [ -n "$name" ] || continue
    printf "  %s = @{ Fixture = %s; Probe = ''; Prep = %s; Args = @() }\n" "$(ps_quote "$name")" "$(ps_quote "$fixture")" \
      "$(ps_quote "$prep")"
  done 3< <(exit_m7_clicks)
  printf '}\n'
  printf '$fixtures = @(%s)\n' "$(for name in $m7_fixtures; do printf "'%s'," "$name"; done | sed 's/,$//')"
  printf '$profileId = %s\n' "$(ps_quote "$m7_profile_id")"
  cat <<'BODY'
if ($Name -eq 'setup') {
  Du
  foreach ($z in $fixtures) { if (-not (Test-Path "C:\HistqQA\data\fx-$z.zip")) { throw "missing C:\HistqQA\data\fx-$z.zip (qa-data.sh fixtures / perf-fixtures)" } }
  if (-not (Test-Path $g)) { throw "no git at $g" }
  if (-not (Test-Path "$f\vm-install.ps1")) { throw "no build at $f (vm-install.ps1 beside its app folder)" }
  Remove-Item -Recurse -Force C:\HistqQA\m7-exit, C:\HistqQA\state\m7-exit-* -ErrorAction SilentlyContinue
  New-Item -ItemType Directory -Force $results | Out-Null
  'setup: ready'
  exit 0
}
if ($Name -eq 'cleanup') {
  Get-ChildItem C:\HistqQA\state\m7-exit-*\Logs\crash.log -ErrorAction SilentlyContinue | ForEach-Object { "crash.log left: $($_.FullName)" }
  Get-Process Histq, git, histq-askpass, git-credential-manager -ErrorAction SilentlyContinue | ForEach-Object { "process left: $($_.ProcessName) $($_.Id)" }
  # A Histq still running holds files in its state folder and build: stopped first, so the removal can finish.
  Get-Process Histq -ErrorAction SilentlyContinue | Stop-Process -Force -PassThru -ErrorAction SilentlyContinue | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue
  $targets = @('C:\HistqQA\m7-exit', 'C:\HistqQA\state\m7-exit-*', "C:\HistqQA\builds\$Run", "$env:USERPROFILE\Downloads\Histq-win-$Run", "$env:USERPROFILE\Downloads\Histq-win-$Run.zip", $PSCommandPath)
  Remove-Item -Recurse -Force $targets -ErrorAction SilentlyContinue
  Get-Service sshd -ErrorAction SilentlyContinue | ForEach-Object { "sshd: $($_.Status), $($_.StartType)" }
  Du
  $left = @($targets | Where-Object { Test-Path $_ } | ForEach-Object { Get-Item $_ -Force -ErrorAction SilentlyContinue } | ForEach-Object { $_.FullName })
  if ($left.Count -gt 0) { "not clean: $($left -join ', ')"; exit 1 }
  'clean'
  exit 0
}
if (-not $runs.ContainsKey($Name)) { throw "unknown run '$Name' (setup, cleanup or a name exit-m7-plan prints)" }
$e = $runs[$Name]
$zip = "C:\HistqQA\data\fx-$($e.Fixture).zip"
if (-not (Test-Path $zip)) { throw "missing $zip" }
if (-not (Test-Path "$f\vm-install.ps1")) { throw "no build at $f" }
$r = "C:\HistqQA\m7-exit\$Name"; $st = "C:\HistqQA\state\m7-exit-$Name"; $o = "$r\$($e.Fixture)"
Remove-Item -Recurse -Force $r, $st -ErrorAction SilentlyContinue
Expand-Archive -Force $zip $r
if (-not (Test-Path "$o\.git")) { throw "no repository at $o after the unzip" }
$c = @('-c', 'user.name=QA', '-c', 'user.email=qa@histq.invalid')
if ($e.Prep -eq 'mergetool') {
  # PowerShell 5 mangles quotes passed to git: the tool goes into .git/config as text (single quotes keep $REMOTE).
  [IO.File]::AppendAllText("$o\.git\config", ('[mergetool "qa"]', '  cmd = cp \"$REMOTE\" \"$MERGED\"', '  trustExitCode = true', '') -join "`n")
  "mergetool.qa.cmd: " + (& $g -C $o config --get mergetool.qa.cmd)
}
if ($e.Prep -in 'profile', 'click-submodule', 'worktree') {
  New-Item -ItemType Directory -Force $st | Out-Null
  [IO.File]::WriteAllText("$st\preferences.json", '{"autoFetchMinutes":0}')
}
if ($e.Prep -in 'profile', 'click-submodule') {
  [IO.File]::WriteAllText("$st\profiles.json", '{"profiles":[{"id":"' + $profileId + '","name":"QA M7","color":"#3A8EE5","identity":{"name":"Histq QA","email":"qa@histq.invalid"},"signing":{"none":{}},"signByDefault":false,"ssh":{"agent":{}}}],"repoProfiles":{},"defaultProfileID":"' + $profileId + '"}')
}
if ($e.Prep -eq 'patch') {
  & $g -C $o diff "--output=$r\conflict.diff" main...conflict
  "patch: $r\conflict.diff"
}
if ($e.Prep -eq 'worktree') {
  & $g -C $o worktree add -q "$r\ops-w2" -b qa-wt ff-target 2>&1 | Out-Null
  "worktrees: " + ((& $g -C $o worktree list) -join ' | ')
}
if ($e.Prep -eq 'click-submodule') {
  # A local submodule sub (lib, made here), moved 2 commits by "Move sub to lib v3", then 1 more unstaged; raw git
  # only, with file transport allowed for these lines alone.
  $lib = "$r\lib"; $cf = $c + @('-c', 'protocol.file.allow=always')
  & $g init -q -b main $lib
  Set-Content "$lib\lib.txt" 'v1'; & $g -C $lib add .; & $g @c -C $lib commit -q -m 'lib v1'
  & $g -C $o stash -q
  & $g @cf -C $o submodule add -q "$lib" sub 2>&1 | Out-Null
  & $g @c -C $o commit -q -m 'Add the sub submodule'
  foreach ($n in 2, 3) { Set-Content "$lib\lib.txt" "v$n"; & $g @c -C $lib commit -qam "lib v$n" }
  & $g @cf -C "$o\sub" pull -q origin main 2>&1 | Out-Null
  & $g -C $o add sub; & $g @c -C $o commit -q -m 'Move sub to lib v3'
  Set-Content "$lib\lib.txt" 'v4'; & $g @c -C $lib commit -qam 'lib v4'
  & $g @cf -C "$o\sub" pull -q origin main 2>&1 | Out-Null
  & $g -C $o stash pop -q
  "log: " + ((& $g -C $o log --format=%s -3) -join ' | ')
}
& $g -C $o update-index -q --refresh 2>&1 | Out-Null
"status: " + ((& $g -C $o status --porcelain) -join ' | ')
$appArgs = @('-HistqStateDir', $st, '-HistqOpen', $o)
for ($i = 0; $i -lt $e.Args.Count; $i += 2) { $appArgs += @($e.Args[$i], ('"' + $e.Args[$i + 1] + '"')) }
& "$f\vm-install.ps1" -Folder $f -Wait -AppArgs $appArgs
$code = $LASTEXITCODE
if ($e.Probe) {
  New-Item -ItemType Directory -Force $results | Out-Null
  $p = "$st\Probes\$($e.Probe)"
  if (Test-Path $p) { Copy-Item -Force $p "$results\$Name.json"; "probe: $results\$Name.json" }
  else { "NO PROBE: $p"; if ($code -eq 0) { $code = 1 } }
}
Get-ChildItem "$st\Logs\crash.log" -ErrorAction SilentlyContinue | ForEach-Object { "CRASH LOG $($_.FullName):"; Get-Content $_.FullName -Tail 40 }
"git processes: " + @(Get-Process git -ErrorAction SilentlyContinue).Count
exit $code
BODY
}

# The checks exit-m7 does not do: the CI, interactive and VM-side items of the M7 exit list (phase 8's Phase verify).
exit_m7_manual() {
  cat <<'NOTE'
Not checked here (phase 8's Phase verify; record each in its ## Results):
  (1) CI: ThreeWayMergeTests and RebaseTodoTests green on the Mac and both archs; the resolve undo/redo rows;
    InteractiveRebaseThroughSequenceEditor passed on x64 and ARM64; the real-junction rows for resolve, chunks, merge
    tool and rebase; the stored-URL refusal rows (WindowsHostAndDriveUrlsInGitmodulesNeverReachGit,
    WindowsRelativeUrlOfAUncOriginIsRefusedBeforeTheClone) ran, none skipped, in the CI test log of both archs.
  (2) Perf is graded above (perf-conflict median tick <= 6 ms, perf-longline <= 12 ms for the diff table, blame and
    conflict pane rows; tool-history <= 160 ms, tool-blame <= 100 ms, editor-recolour median <= 350 ms).
  (4) Real clicks, after the probe runs and before Cleanup, one session per line above in this order, each in the
    order it passed in its phase (vm-install stops every running Histq: finish a session and close its window before
    the next line). Start each click line in the background (README VM chain 5b); check focus with vmpal_tree before
    every click:
    click-patch (phase 4): Repository > Apply Patch... C:\HistqQA\m7-exit\click-patch\conflict.diff > Apply to
      Working Tree -> "Applied with conflicts" and conflict.txt, the first conflicted file, selected with its editor
      open at once; tick A, then click app.txt -> the leave prompt (Save / Don't Save / Cancel) -> Save -> resolved.
    click-conflicts (phase 4, the merge stopped): click lf.txt's conflicted row -> the editor; tick A in conflict 1
      only -> Save -> "You have unresolved conflicts" -> Create Conflict Chunks (stays conflicted); tick A in 1 and B
      in 2 -> Save Output -> lf.txt staged (git ls-files -u lf.txt empty, its index blob = the Output) -> toolbar
      Undo -> back in Conflicted -> Redo -> staged; image.bin chooser -> Take A -> resolved; deleted.txt chooser ->
      Keep File -> resolved; Settings > General > Merge tool = qa -> crlf.txt -> Open in external merge tool ->
      staged, editor closed.
    click-rebase (phase 5, app.txt dirty throughout): Squash 2 Commits -> message sheet -> one commit, app.txt kept;
      the detail panel's pencil on an older commit -> Reword -> message changed; Interactive Rebase from Here with an
      Edit row -> the banner's Continue, with the warning toast "Interactive rebase stopped" (autostash pending) ->
      Continue completes, app.txt back; Interactive Rebase main onto conflict -> stops on conflicts -> WIP ->
      conflict.txt -> editor -> tick B -> Save -> Continue completes; toolbar Undo restores main from before it.
    click-submodule (phase 6): WIP -> sub: the card "Submodule sub: <a> -> <b>, 1 commit ahead" with Open Submodule,
      Stage and the commit row; the commit "Move sub to lib v3" -> sub: "2 commits ahead" with its two
      commits; Stage All and commit from the WIP panel -> the new HEAD row selected and its detail shown (no
      skeleton); "Fast-forward conflict to main" fails -> the footer's Activity Log button -> the modal lists the
      failure with git's text above the commit, newest first; Copy puts the failure text on the clipboard.
    click-worktree (phase 7): Worktrees card > ops-w2 > Open in New Tab -> the ops-w2 tab wears the worktree mark at
      its icon's lower-left; Icon Color > Orange on the ops tab -> both tabs orange; View > Move Tabs to the Left ->
      the vertical panel shows both and the mark; the graph's worktree badges: record the badge check (100 % and
      200 % when the VM can switch scale).
  (5) No credential or prompt window at any time (vmpal_tree); no CRASH LOG line from any run and none listed by
    Cleanup; "git processes: 0" after each probe run and no process listed by Cleanup.
  (6) du of C:\HistqQA from Setup and Cleanup recorded (builds, Downloads, fixture copies and state folders of the run
    removed); Cleanup's sshd line says Stopped, Manual.
NOTE
}

exit_m7_plan() {
  [ $# -le 1 ] || usage
  local dir="${1-$HOME/Downloads/HistqQA-probes/m7-exit}" count index=0
  # The "First:" line's rm -f is run as printed: no empty folder, /, $HOME or a quote that ends its quoting.
  while [ "${dir%/}" != "$dir" ]; do dir="${dir%/}"; done
  case "$dir" in
    "" | "${HOME%/}" | *"'"*)
      echo "qa-data: refused results folder '${1-}': empty, /, \$HOME or holding a single quote (its rm -f line is run as printed)" >&2
      exit 2 ;;
  esac
  local name fixture probe check prep rest names zips exec
  exec="\"\$VMPAL\" --cli exec \"Windows VM 2\" --timeout 30m -- powershell.exe -NoProfile -ExecutionPolicy Bypass -File '$m7_runner' -Run \"\${RUN:?set RUN}\" -Name"
  count="$(exit_m7_runs | grep -c .)"
  zips="$(for name in $m7_fixtures; do printf 'fx-%s, ' "$name"; done)"
  echo "M7 exit run: $count probe runs in Windows VM 2 on the phase 8 CI build (README.md, VM chain), then:"
  echo "  windows/scripts/qa-data.sh exit-m7 $dir"
  echo "Fixtures (on the Mac): windows/scripts/qa-data.sh fixtures ~/Downloads/HistqQA-data ops conflicts and"
  echo "  windows/scripts/qa-data.sh perf-fixtures ~/Downloads/HistqQA-data; copy ${zips%, } .zip to"
  echo "  'Windows VM 2:C:\\HistqQA\\data' (Setup checks each one)."
  echo "Runner (on the Mac, once per build of this script): windows/scripts/qa-data.sh exit-m7-script >"
  echo "  ~/Downloads/HistqQA-data/m7x-run.ps1 && \"\$VMPAL\" --cli cp ~/Downloads/HistqQA-data/m7x-run.ps1 'Windows VM 2:C:\\HistqQA\\data'"
  echo "  It holds every run below (fixture, prep, flags, probe file), so each VM line is short: run it as printed on"
  echo "  the Mac (or as vmpal_exec: command powershell.exe, args -NoProfile -ExecutionPolicy Bypass -File $m7_runner"
  echo "  -Run <RUN> -Name <name>, timeoutSeconds 1800). Set RUN=<CI run id> in the Mac shell first (the build unzipped in"
  echo "  Downloads\\Histq-win-<RUN>\\<RUN>, vm-install.ps1 beside its app folder). A run unzips a fresh fixture into"
  echo "  C:\\HistqQA\\m7-exit\\<name>, empties C:\\HistqQA\\state\\m7-exit-<name>, does its prep, runs the build with"
  echo "  -Wait, copies its probe file to $m7_results\\<name>.json, prints any CRASH LOG and the git processes"
  echo "  left, and exits with Histq's code (0 expected; 1 when no probe file was written)."
  # Only this plan's own file names are removed, never the folder: a results dir given by mistake loses nothing else;
  # exit-m7 refuses a folder holding any other file.
  names=$(exit_m7_expected | tr '\n' ' ')
  echo "  First: mkdir -p '$dir' && (cd '$dir' && rm -f ${names% })"
  echo
  echo "Setup (VM): du, the fixtures, git and the build checked, C:\\HistqQA\\m7-exit and the m7-exit state folders"
  echo "  emptied (expect setup: ready, exit 0):"
  echo "  run:   $exec setup"
  while IFS='|' read -r name fixture probe check prep rest <&3; do
    [ -n "$name" ] || continue
    index=$((index + 1))
    echo
    echo "[$index/$count] $name  (fx-$fixture.zip, $probe, check $check${prep:+, prep $prep})"
    echo "  run:   $exec $name"
    printf "  fetch: rm -f '%s/%s.json' && \"\$VMPAL\" --cli cp 'Windows VM 2:%s\\%s.json' '%s/'\n" \
      "$dir" "$name" "$m7_results" "$name" "$dir"
  done 3< <(exit_m7_runs)
  echo
  echo "Real clicks (item (4) below), after the runs, one session at a time in this order, each started in the"
  echo "  background with a 3-hour timeout (the VM tool stops the app when its command returns; the line ends when the"
  echo "  window closes):"
  while IFS='|' read -r name fixture prep <&3; do
    [ -n "$name" ] || continue
    echo "  run:   ${exec/--timeout 30m/--timeout 180m} $name"
  done 3< <(exit_m7_clicks)
  echo
  echo "Cleanup (VM), after the real clicks: lists any crash.log and process left, stops any Histq, removes"
  echo "  C:\\HistqQA\\m7-exit, the m7-exit state folders, this run's build and Downloads copies and the runner, prints"
  echo "  sshd's state and du, then every target still there (expect no crash.log or process line, sshd Stopped, Manual,"
  echo "  then clean, exit 0; not clean: <paths> and exit 1 when a removal failed):"
  echo "  run:   $exec cleanup"
  echo "  Then rm -rf ~/Downloads/Histq-win/\"\${RUN:?set RUN}\"* on the Mac."
  echo
  exit_m7_manual
}

# exit_m7_check <check> <file> <spec>: one run's check (see exit_m7_runs); exits 1 on a FAIL.
exit_m7_check() {
  local check="$1" file="$2" spec="$3"
  case "$check" in
    oprun-selection) exit_m4_probe spec "$file" "$spec" && check_oprun "$file" --selection ;;
    writes) exit_m4_probe spec "$file" "$spec" && check_conflict_writes "$file" ;;
    writes:*) exit_m4_probe spec "$file" "$spec" && check_conflict_writes "$file" --chooser "${check#writes:}" ;;
    rebase) exit_m4_probe spec "$file" "$spec" && check_rebase "$file" ;;
    # The activity log records no spec (and its op-run.json the checkout's URL redacted): the log itself is graded.
    activity)
      check_activity "$file" --secret qa-secret "Checkout https://example.invalid/x failed" "Create branch qa-activity" ;;
    *) exit_m4_check "$check" "$file" "$spec" ;;
  esac
}

exit_m7() {
  [ $# -eq 1 ] || usage
  local dir="$1" expected entry base unknown="" passed=0 failures="" total=0
  local name fixture probe check prep rest spec file out
  [ -d "$dir" ] || { echo "qa-data: no such folder: $dir" >&2; exit 2; }
  # Only this plan's files: a stale or misnamed one is never graded (the M4 lesson), so the folder is refused.
  expected="$(exit_m7_expected | tr '\n' ' ')"
  while IFS= read -r entry; do
    base="${entry##*/}"
    if [ "$base" = .DS_Store ]; then
      echo "WARN  ignored: $base"
    elif [ ! -f "$entry" ] || ! has_word "$base" "$expected"; then
      unknown="$unknown $base"
    fi
  done < <(find "$dir" -mindepth 1 -maxdepth 1)
  if [ -n "$unknown" ]; then
    echo "FAIL  not from exit-m7-plan's list (stale or misnamed, never graded):$unknown"
    echo "exit-m7: FAIL, $dir refused: empty it and copy the run's files again (expected: ${expected% })"
    exit 1
  fi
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
    if out="$( (exit_m7_check "$check" "$file" "$spec") 2>&1)"; then
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "PASS  $name"
      passed=$((passed + 1))
    else
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "FAIL  $name"
      failures="$failures $name"
    fi
  done 3< <(exit_m7_runs)
  echo
  if [ -n "$failures" ]; then
    echo "exit-m7: FAIL, $passed of $total passed; failed:$failures"
  else
    echo "exit-m7: PASS, $passed of $total passed"
  fi
  exit_m7_manual
  [ -z "$failures" ]
}

# The M8 exit run (phase 20). Every launch below is one that passed in WinVM2 in M8 phases 2-19 (each phase file's
# ## Results), on the build windows/scripts/vm-build.sh publishes to C:\Build\Histq\out\arm64 (plan README "Build in
# WinVM2, not on CI"; no CI artifact, no <RUN>), with fresh fixtures and state folders. Each run is one PowerShell line
# (as exit-m6's), its probe file fetched through <results-dir>-incoming (seven runs write pr.json).
m8_vm='WinVM2'
m8_root='C:\HistqQA\m8-exit'
m8_persist='C:\HistqQA\persist\m8-github'
m8_demo='C:\HistqQA\data\m8-pr-stub\demo'
m8_launch="\$f='C:\\Build\\Histq\\out\\arm64'; & \$f\\vm-install.ps1 -Folder \$f -Wait -AppArgs "
m8_du="'{0:N0} bytes in C:\\HistqQA' -f (Get-ChildItem C:\\HistqQA -Recurse -Force -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum"

# The M8 exit run's probe runs in VM order, fields split at "|": the result's name (<results-dir>/<name>.json), the
# setup (none: only its emptied state folder; pr-stub: the pr-stub-repo fixture made again with -Force and its demo repo
# opened, as phases 9-19 ran it; graph-other: a fresh fx-avatars copy, the graph fixture with phase 18's commit by
# other@histq.invalid built in (since M9 task 13.5, whose agent commits the avatar run now needs: it fails on fx-graph);
# ops-sync: a fresh fx-ops copy with exit-m6's sync prep, ops: a fresh fx-ops copy, both with auto-fetch off (phase 19);
# zip:<fixture>: a fresh fx-<fixture> copy; persist: the persistent profile's own state folder and demo repo, never
# emptied), the file copied from <stateDir>\Probes, the check (html, html-interactive, signin, pr, avatars, sync,
# toasts, refused, tool:<ms>, recolour:<ms>), the fields its JSON must record (k=v,...: a file from another run is
# never graded as this one; - for the perf runs, whose spec exit-m4's spec check compares) and the probe's flags as
# flag|value pairs (the first value is the spec a perf run records). Issues, Create PR and the PR chips (phase 10) are
# the github-pr run's phase10 steps; the review extras (phase 17) are every pr run's reviewExtras. The perf runs are
# exit-m4's rows with the flags phase 18 measured them with. pr-real, the real GitHub check, is last.
exit_m8_runs() {
  cat <<'RUNS'
html|none|html-run.json|html|mode=auto|-HistqHtmlRun|auto|-HistqWindowSize|1280,800
html-interactive|none|html-run.json|html-interactive|mode=interactive|-HistqHtmlRun|interactive|-HistqWindowSize|1280,800
signin-github|none|signin.json|signin|kind=github|-HistqGitHubStub|YES|-HistqSignInRun|github
signin-gitlab|none|signin.json|signin|kind=gitlab|-HistqGitHubStub|YES|-HistqHostingStubKind|gitlab|-HistqSignInRun|gitlab
signin-azure|none|signin.json|signin|kind=azure|-HistqGitHubStub|YES|-HistqHostingStubKind|azure|-HistqSignInRun|azure
signin-refused|none|signin.json|refused|kind=github|-HistqSignInRun|github
github-pr|pr-stub|pr.json|pr|mode=stub,host=github,stubPageSeed=false|-HistqGitHubStub|YES|-HistqGitHubStubDelay|300|-HistqPrRun|stub
github-seeded|pr-stub|pr.json|pr|mode=stub,host=github,stubPageSeed=true|-HistqGitHubStub|YES|-HistqStubPageSeed|YES|-HistqGitHubStubDelay|300|-HistqPrRun|stub
gitlab-pr|pr-stub|pr.json|pr|mode=stub,host=gitlab,stubPageSeed=false|-HistqGitHubStub|YES|-HistqHostingStubKind|gitlab|-HistqGitHubStubDelay|300|-HistqPrRun|stub
gitlab-seeded|pr-stub|pr.json|pr|mode=stub,host=gitlab,stubPageSeed=true|-HistqGitHubStub|YES|-HistqHostingStubKind|gitlab|-HistqStubPageSeed|YES|-HistqGitHubStubDelay|300|-HistqPrRun|stub
bitbucket-pr|pr-stub|pr.json|pr|mode=stub,host=bitbucket,stubPageSeed=false|-HistqGitHubStub|YES|-HistqHostingStubKind|bitbucket|-HistqGitHubStubDelay|300|-HistqPrRun|stub
bbdc-pr|pr-stub|pr.json|pr|mode=stub,host=bbdc,stubPageSeed=false|-HistqGitHubStub|YES|-HistqHostingStubKind|bbdc|-HistqGitHubStubDelay|300|-HistqPrRun|stub
azure-pr|pr-stub|pr.json|pr|mode=stub,host=azure,stubPageSeed=false|-HistqGitHubStub|YES|-HistqHostingStubKind|azure|-HistqGitHubStubDelay|300|-HistqPrRun|stub
pr-refused|pr-stub|pr.json|refused|mode=stub|-HistqPrRun|stub
avatars|graph-other|avatars.json|avatars|kind=GitHub|-HistqGitHubStub|YES|-HistqAvatarRun|stub
avatars-gl|graph-other|avatars.json|avatars|kind=GitLab|-HistqGitHubStub|YES|-HistqHostingStubKind|gitlab|-HistqAvatarRun|stub
sync|ops-sync|sync.json|sync|name=m6x|-HistqSyncProbe|m6x
toasts|ops|toasts.json|toasts|name=m6x|-HistqToastProbe|m6x
RUNS
  local name fixture probe check prep rest
  while IFS='|' read -r name fixture probe check prep rest; do
    case "$name" in
      tool-history | tool-blame | editor-recolour)
        echo "perf-${name#*-}|zip:$fixture|$probe|$check|-|$rest|-HistqGitHubStub|YES|-HistqAvatarMode|real" ;;
    esac
  done < <(exit_m4_runs)
  echo "pr-real|persist|pr.json|pr|mode=real,host=github|-HistqPrRun|real:2"
}

# The file names exit-m8 expects in its results folder, one per line: every run's <name>.json.
exit_m8_expected() {
  local name rest
  while IFS='|' read -r name rest; do
    [ -n "$name" ] && echo "$name.json"
  done < <(exit_m8_runs)
}

# exit_m8_persist_id: QaFlags.PersistentProfileIdText, read as persist-profile reads it.
exit_m8_persist_id() {
  local source="$repo_root/windows/src/Histq.App/Debug/QaFlags.cs" id
  [ -f "$source" ] || die "no $source: the persistent profile id is read from QaFlags.PersistentProfileIdText"
  id="$(sed -n 's/.*const string PersistentProfileIdText = "\([^"]*\)";.*/\1/p' "$source")"
  [[ "$id" =~ ^[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}$ ]] ||
    die "QaFlags.PersistentProfileIdText not found once as an upper-case GUID in $source"
  printf '%s\n' "$id"
}

# exit_m8_needs <name> <setup>: what a run expects and does, beyond Setup.
exit_m8_needs() {
  case "$1" in
    html) echo "nothing (no repo tab); 1280 x 800 px client size; the WebView2 runtime" ;;
    html-interactive)
      echo "start the ps line in the background (README VM chain 5b), then with vmpal_tree / vmpal_act (focus checked"
      echo "         first): at the status HTMLRUN READY a real wheel (vmpal_scroll) over the hostile page's box, then a"
      echo "         real click on QA LINK (within 120 s); at HTMLRUN READY2 a real wheel over the 2.5 MB page (within"
      echo "         60 s); it ends at HTMLRUN DONE" ;;
    signin-*refused | pr-refused) echo "no hosting stub flag: refused before anything (exit 2, zero requests)" ;;
    signin-*) echo "nothing (a fresh random profile id, Disconnect at its end; the persistent target is compared, never touched)" ;;
    *-pr | *-seeded) echo "the pr-stub-repo fixture, made again by the line (C:\\HistqQA\\data\\m8-pr-stub.ps1 -Force)" ;;
    avatars*) echo "an empty avatar cache (the emptied state folder); no -HistqAvatarMode (the run sets the mode)" ;;
    sync | toasts) echo "nothing but the fixture (local bare remotes only); the name m6x as phase 19 ran it" ;;
    perf-*) echo "the perf fixtures (qa-data.sh perf-fixtures); real avatars on the stub (phase 18's regression gates)" ;;
    pr-real) echo "the fresh device-flow sign-in above, on the persistent profile; no hosting stub flag" ;;
  esac
}

# exit_m8_ps <name> <setup> <state> <flags>: the run's PowerShell line (one argument for -Command).
exit_m8_ps() {
  local name="$1" setup="$2" state="$3" flags="$4" root="$m8_root\\$1" open="" args flag value
  local git="\$g='C:\\Program Files\\Git\\cmd\\git.exe'; "
  case "$setup" in
    none) printf 'Remove-Item -Recurse -Force %s -ErrorAction SilentlyContinue; ' "$state" ;;
    pr-stub)
      printf '& C:\\HistqQA\\data\\m8-pr-stub.ps1 -Force | Select-Object -Last 1; '
      printf 'Remove-Item -Recurse -Force %s -ErrorAction SilentlyContinue; ' "$state"
      open="$m8_demo" ;;
    graph-other)
      # fx-avatars already holds the Other-author commit (and M9 task 13.5's agent commits): no commit made here.
      printf '$r='"'"'%s'"'"'; Remove-Item -Recurse -Force $r, %s -ErrorAction SilentlyContinue; ' "$root" "$state"
      printf 'Expand-Archive -Force C:\\HistqQA\\data\\fx-avatars.zip $r; '
      open="$root\\avatars" ;;
    ops | ops-sync)
      printf '%s$r='"'"'%s'"'"'; $o="$r\\ops"; Remove-Item -Recurse -Force $r, %s -ErrorAction SilentlyContinue; ' \
        "$git" "$root" "$state"
      printf 'Expand-Archive -Force C:\\HistqQA\\data\\fx-ops.zip $r; '
      if [ "$setup" = ops-sync ]; then
        exit_m6_prep sync "$name"
        printf '& $g -C $o update-index -q --refresh; '
      fi
      exit_m6_seed - ops "$state"
      open="$root\\ops" ;;
    zip:*)
      printf '$r='"'"'%s'"'"'; Remove-Item -Recurse -Force $r, %s -ErrorAction SilentlyContinue; ' "$root" "$state"
      printf 'Expand-Archive -Force C:\\HistqQA\\data\\fx-%s.zip $r; ' "${setup#zip:}"
      open="$root\\${setup#zip:}" ;;
    persist)
      # Never emptied: only this run's own outputs go, so an older pr.json is never fetched as this run's.
      printf 'Remove-Item -Force %s\\Probes\\pr.json, %s\\Logs\\crash.log -ErrorAction SilentlyContinue; ' "$state" "$state"
      open="$m8_persist\\demo" ;;
    *) die "unknown exit-m8 setup '$setup'" ;;
  esac
  # vm-install joins -AppArgs with spaces: every probe value is quoted for Histq.exe's own command line.
  args="'-HistqStateDir','$state'"
  [ -z "$open" ] || args="$args,'-HistqOpen','$open'"
  while [ -n "$flags" ]; do
    flag="${flags%%|*}"
    flags="${flags#*|}"
    value="${flags%%|*}"
    if [ "$value" = "$flags" ]; then flags=""; else flags="${flags#*|}"; fi
    args="$args,'$flag','\"$value\"'"
  done
  printf '%s%s; "exit=$LASTEXITCODE"\n' "$m8_launch" "$args"
}

# exit_m8_grader <check> <file>: the stand-alone grader line of a run (exit-m8 also checks the planned fields), or a
# note in parentheses for the checks only exit-m8 runs (refused, recolour).
exit_m8_grader() {
  case "$1" in
    html) echo "check-html '$2'" ;;
    html-interactive) echo "check-html '$2' --interactive" ;;
    signin | pr | toasts) echo "check-$1 '$2'" ;;
    avatars) echo "check-avatars '$2' --m8" ;;
    sync) echo "check-sync '$2' m6x" ;;
    tool:*) echo "check-tool '$2' ${1#tool:}" ;;
    recolour:*) echo "(graded only by exit-m8: the recolour median <= ${1#recolour:} ms, as exit-m4 grades it)" ;;
    refused) echo "(graded only by exit-m8: refused, exit 2, zero requests)" ;;
  esac
}

# exit_m8_print_run <index> <count> <dir> <name> <setup> <probe> <check> <fields> <flags>: one run's lines.
exit_m8_print_run() {
  local index="$1" count="$2" dir="$3" name="$4" setup="$5" probe="$6" check="$7" fields="$8" flags="$9" state grader
  if [ "$setup" = persist ]; then state="$m8_persist\\state"; else state="C:\\HistqQA\\state\\m8-exit-$name"; fi
  echo
  [ "$fields" = - ] && fields="its spec"
  echo "[$index/$count] $name  ($setup, $probe, check $check, fields $fields)"
  echo "  needs: $(exit_m8_needs "$name")"
  printf '  ps:    '
  exit_m8_ps "$name" "$setup" "$state" "$flags"
  printf "  fetch: rm -f '%s/%s.json' '%s-incoming/%s' && \"\$VMPAL\" --cli cp '%s:%s\\\\Probes\\\\%s' '%s-incoming/' && mv '%s-incoming/%s' '%s/%s.json'\n" \
    "$dir" "$name" "$dir" "$probe" "$m8_vm" "$state" "$probe" "$dir" "$dir" "$probe" "$dir" "$name"
  printf '  crash: "$VMPAL" --cli exec "%s" --timeout 1m -- powershell.exe -NoProfile -Command ' "$m8_vm"
  printf '"Get-Content %s\\Logs\\crash.log -ErrorAction SilentlyContinue"\n' "$state"
  grader="$(exit_m8_grader "$check" "$dir/$name.json")"
  case "$grader" in
    "("*) echo "  check: $grader" ;;
    *) echo "  check: windows/scripts/qa-data.sh $grader" ;;
  esac
}

# The real-click sessions (no probe: the window stays up until it is closed), fields name|setup|flags as
# exit_m8_runs: click-github (phases 8-10 on the GitHub stub), click-gitlab (phase 12, the seeded stub MR),
# click-bitbucket (phase 14), click-avatars (phase 18, the avatars run's repo on the stub, no -HistqAvatarMode: the
# flag would win over the Settings picker) and
# click-menus (phase 19: a fresh fx-ops copy with a stash, a linked worktree and an untracked file, auto-fetch off).
exit_m8_clicks() {
  cat <<'CLICKS'
click-github|pr-stub|-HistqGitHubStub|YES
click-gitlab|pr-stub|-HistqGitHubStub|YES|-HistqHostingStubKind|gitlab|-HistqStubPageSeed|YES
click-bitbucket|pr-stub|-HistqGitHubStub|YES|-HistqHostingStubKind|bitbucket
click-avatars|graph-other|-HistqGitHubStub|YES
click-menus|ops|-
CLICKS
}

# The checks exit-m8 does not do: the build, Mac, interactive and VM-side items of the M8 exit list (phase 20's Phase
# verify), and the user-run checks the phases left.
exit_m8_manual() {
  cat <<'NOTE'
Not checked here (phase 20's Phase verify; record each in its ## Results):
  (1) Build and tests: vm-build.sh -Test (Setup) published the app and ran Histq.Core.Tests and Histq.Platform.Tests
    natively on ARM64 with 0 failed (record both counts); every hosting suite is in Histq.Core.Tests. CI runs only when
    windows-port is pushed at the M8 exit (README "Build in WinVM2, not on CI").
  (2) Core pr-open lines equal the Mac's for all five hosts: PROpenRequestTests (it asserts the lines recorded from
    76522de in phase 7.1) passed in that test run and on the Mac:
    ~/.dotnet/dotnet test windows/tests/Histq.Core.Tests/Histq.Core.Tests.csproj --filter "FullyQualifiedName~PROpenRequestTests"
  (3) The real GitHub check above: the fresh device-flow sign-in (Disconnect, then Add Account on the same profile and
    state folder), pr-real graded here (10-17 requests per open, 2-4 per reply and resolve, clean-up ok), the Mac
    read-back (the reply 404, the thread unresolved).
  (4) Real clicks, after the probe runs and before the real GitHub check, one session at a time in this order
    (vm-install stops every running Histq: close a session's window before the next line). Check focus with vmpal_tree
    before every click; mask on for clicks and typing:
    click-github (phases 8-10, GitHub stub): the sidebar's PRs tab capsule, and the three capsules still whole at the
      narrowest sidebar width; a wheel over the PR list scrolls it; the PR list and header glyphs drawn (no boxes);
      #1 opens with its placeholder at once, then the header (back, title, #1, state pill, reload, Open on GitHub),
      still laid out at a 480 px wide window; Conversation: the reply row grows while typing, the reaction picker
      opens, a comment's menu lists Edit, Quote reply, Copy Markdown; the merge box (status, Checks / Comments /
      Approvals, Merge commit picker, Checkout Locally, Close, link) and the side column; Merge -> "Merge #1?" with the
      Mac wording -> Merge -> no error (the stub keeps no merge); Files changed -> hover shows "+" with its tooltip ->
      "Comment on line 3" -> type -> Comment -> a thread card under line 3 with a reply box; the #1 chip on the
      origin/feature badge; right-click it -> Create Pull Request from origin/feature... -> main <- feature, title
      Feature, description from the template ("## Summary", the marker line) -> Create -> #3 opens in panel 2; New Tab
      -> Clone... -> Source GitHub (the default), "5 repositories", search "dot" -> dotfiles -> location
      C:\HistqQA\data\m8-pr-stub -> Clone -> the dotfiles tab opens from the local hosted copy.
    click-gitlab (phase 12, GitLab stub with the page seed): MRs tab with !1 and the !1 graph chip; the MR header
      "stub requested to merge feature into main ...", tabs Overview / Commits / Pipelines / Changes, the Review pending
      card, the award bar, the Approve box, the merge box "Ready to merge!" with Rebase source branch, Delete source
      branch and Squash commits, the Activity sort toggle (its arrow flips, the description stays first), the sidebar
      rows with Edit; Squash + Merge -> "Squash and Merge !1? ..." -> Cancel.
    click-bitbucket (phase 14, Bitbucket Cloud stub): PRs tab (My PRs #1, Review requested #2, All open); the header
      with Approve / Request changes; the merge area (Merge commit picker, Close source branch ticked, Checkout Locally,
      Close Pull Request); the sidebar's Builds, Reports, Merge checks, Reviewers, Tasks; Create a task "Windows QA
      task" + Enter -> Tasks 1 with the task; Merge -> "Merge #1? ..." -> Cancel.
    click-avatars (phase 18; no phase listed a click for it, the avatars runs grade it: a look by eye only): Settings >
      General > Avatars > Commit avatars: Real -> the stub's picture in the graph's nodes, the selected commit's
      detail and a Ctrl multi-selection's rows, the other@histq.invalid author still drawn generated; Colored -> the
      graph, the detail and the rows redrawn in it; back to Generated.
    click-menus (phase 19, the user-run follow-up): the red destructive items as drawn: readable on hover, press and
      keyboard focus, and a disabled red item grey, in the branch, tag, stash (stash@{0}), remote (origin), worktree
      (ops-w2), commit row, WIP row (qa-untracked.txt) and graph badge Delete menus. The submodule menu is graded by
      the toasts run's menus step only (fx-ops has no submodule); the rejected push's Pull card by the sync run (its
      real button).
  (5) User-run, not part of this run (each phase's Follow-ups): gate (c) of the WebView2 page at 100 % display scale
    (phase 2; WinVM2 runs at 200 % and its shared scale is not changed); the loopback checks of phase 5 (two Bitbucket
    sign-ins back to back on port 47823, Azure's http://localhost redirect from a real browser, the text for a port
    Windows refuses: real Bitbucket and Microsoft accounts, outside the Real GitHub rules); a Bitbucket sign-in (no
    -HistqSignInRun kind for it: the run knows github, gitlab and azure); the PR chip refreshed on window activation
    (phase 10.4: needs a pull request made elsewhere on a real host, which the Real GitHub rules forbid).
  (6) No crash.log: every run's crash line and Cleanup's list; no token in any probe JSON (exit-m8's leak-grep) or log
    (Cleanup's token grep); no credential or prompt window at any time (vmpal_tree).
  (7) VM cleaned: du of C:\HistqQA from Setup and Cleanup recorded; the persistent token deleted and cmdkey /list
    showing no Histq/ target at all; C:\HistqQA\persist removed; sshd Stopped, Manual (Cleanup's line); the build
    output removed after the run, WinVM2's diskUsedGB before and after reported; the final report tells the user to
    revoke the Histq grant at github.com/settings/applications (a local delete does not revoke it).
NOTE
}

exit_m8_plan() {
  [ $# -le 1 ] || usage
  local dir="${1-$HOME/Downloads/HistqQA-probes/m8-exit}" count index=0
  # The "First:" line's rm -f is run as printed: no empty folder, /, $HOME or a quote that ends its quoting.
  while [ "${dir%/}" != "$dir" ]; do dir="${dir%/}"; done
  case "$dir" in
    "" | "${HOME%/}" | *"'"*)
      echo "qa-data: refused results folder '${1-}': empty, /, \$HOME or holding a single quote (its rm -f line is run as printed)" >&2
      exit 2 ;;
  esac
  local name setup probe check fields rest names probes id run_real=""
  local exec="\"\$VMPAL\" --cli exec \"$m8_vm\""
  id="$(exit_m8_persist_id)"
  count="$(exit_m8_runs | grep -c .)"
  echo "M8 exit run: $count probe runs in $m8_vm on the vm-build.sh build (plan README, VM chain; pr-real is the real"
  echo "  GitHub check), then:"
  echo "  windows/scripts/qa-data.sh exit-m8 $dir"
  echo "Build (on the Mac; VMBUILD chain, only when no other session builds in $m8_vm): bash windows/scripts/vm-build.sh -Test"
  echo "  -> C:\\Build\\Histq\\out\\arm64 (app\\Histq.exe, vm-install.ps1 beside it), Core and Platform tests 0 failed."
  echo "Fixtures (on the Mac): windows/scripts/qa-data.sh fixtures ~/Downloads/HistqQA-data avatars ops and"
  echo "  windows/scripts/qa-data.sh perf-fixtures ~/Downloads/HistqQA-data; copy fx-avatars, fx-ops, fx-big-1m,"
  echo "  fx-deep-file and fx-big-file .zip to '$m8_vm:C:\\HistqQA\\data'; then"
  echo "  windows/scripts/qa-data.sh pr-stub-repo > ~/Downloads/HistqQA-data/m8-pr-stub.ps1 &&"
  echo "  \"\$VMPAL\" --cli cp ~/Downloads/HistqQA-data/m8-pr-stub.ps1 '$m8_vm:C:\\HistqQA\\data' (the pr runs make it again)."
  echo "Each run: its \"ps\" line is one PowerShell argument, given as is (no Mac shell quoting) to $m8_vm's vmpal_exec:"
  echo "  command powershell.exe, args -NoProfile -ExecutionPolicy Bypass -Command <ps>, timeoutSeconds 1800 (or saved"
  echo "  as an ASCII .ps1 in C:\\HistqQA\\data and run with -File). It empties the run's root (C:\\HistqQA\\m8-exit\\<name>)"
  echo "  and state folder (C:\\HistqQA\\state\\m8-exit-<name>), makes a fresh fixture, then runs the build and prints"
  echo "  exit=<Histq's code> (0 expected; 2 for the refused runs). Then its \"fetch\" line, then its \"crash\" line (expect"
  echo "  no output); its \"check\" line grades it alone (but the refused and recolour runs, graded only by exit-m8)."
  echo "  PowerShell 5 Start-Process splits an argument at spaces: every -AppArgs value is passed as '\"<value>\"'."
  # Only this plan's own file names are removed, never the folder: a results dir given by mistake loses nothing else;
  # exit-m8 refuses a folder holding any other file (incoming copies land beside it, not in it).
  names=$(exit_m8_expected | tr '\n' ' ')
  probes=$(exit_m8_runs | cut -d'|' -f3 | sort -u | tr '\n' ' ')
  echo "  First: mkdir -p '$dir' '$dir-incoming' && (cd '$dir' && rm -f ${names% }) && (cd '$dir-incoming' && rm -f ${probes% })"
  echo
  echo "Setup (VM): du, then the fixtures, git, the build, the pr-stub script and the persistent profile checked,"
  echo "  C:\\HistqQA\\m8-exit and the m8-exit state folders emptied, the Histq/ credentials listed (expect only the"
  echo "  persistent profile's Histq/github.$id.github.com, no note, then setup: ready):"
  echo "  du:    $m8_du"
  printf '  ps:    %s' "\$g='C:\\Program Files\\Git\\cmd\\git.exe'; \$b='C:\\Build\\Histq\\out\\arm64'; "
  printf '%s' "foreach (\$z in 'avatars', 'ops', 'big-1m', 'deep-file', 'big-file') { if (-not (Test-Path \"C:\\HistqQA\\data\\fx-\$z.zip\")) { throw \"missing C:\\HistqQA\\data\\fx-\$z.zip (qa-data.sh fixtures / perf-fixtures)\" } }; "
  printf '%s' "if (-not (Test-Path \$g)) { throw \"no git at \$g\" }; "
  printf '%s' "if (-not (Test-Path \"\$b\\vm-install.ps1\") -or -not (Test-Path \"\$b\\app\\Histq.exe\")) { throw \"no build at \$b (vm-build.sh)\" }; "
  printf '%s' "if (-not (Test-Path C:\\HistqQA\\data\\m8-pr-stub.ps1)) { throw 'missing C:\\HistqQA\\data\\m8-pr-stub.ps1 (qa-data.sh pr-stub-repo)' }; "
  printf '%s' "if (-not (Test-Path $m8_persist\\state\\profiles.json)) { 'note: no persistent profile in $m8_persist: seed it (below) before the real GitHub check' }; "
  printf '%s' "Remove-Item -Recurse -Force $m8_root, C:\\HistqQA\\state\\m8-exit-* -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $m8_root | Out-Null; "
  printf '%s\n' "cmdkey.exe /list | Select-String -SimpleMatch 'Histq/' | ForEach-Object { 'credential: ' + \$_.Line.Trim() }; 'setup: ready'"
  echo "  Seed a missing persistent profile (README \"Persistent sign-in\"; the real GitHub check's sign-in then adds the"
  echo "  account): windows/scripts/qa-data.sh persist-profile > ~/Downloads/HistqQA-data/m8-persist.ps1 &&"
  echo "  \"\$VMPAL\" --cli cp ~/Downloads/HistqQA-data/m8-persist.ps1 '$m8_vm:C:\\HistqQA\\data' && $exec --timeout 2m --"
  echo "  powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m8-persist.ps1"
  while IFS='|' read -r name setup probe check fields rest <&3; do
    [ -n "$name" ] || continue
    index=$((index + 1))
    if [ "$setup" = persist ]; then
      run_real="$index|$name|$setup|$probe|$check|$fields|$rest"
      continue
    fi
    exit_m8_print_run "$index" "$count" "$dir" "$name" "$setup" "$probe" "$check" "$fields" "$rest"
  done 3< <(exit_m8_runs)
  echo
  echo "Real clicks (item (4) below), after the probe runs: one \"ps\" line per session, started in the background with"
  echo "  timeoutSeconds 10800 (the VM tool stops the app when its command returns; the line ends when the window closes):"
  local flags
  while IFS='|' read -r name setup flags <&3; do
    [ -n "$name" ] || continue
    [ "$flags" = - ] && flags=""
    printf '  %-15s ' "$name:"
    if [ "$name" = click-menus ]; then
      # fx-ops plus a stash (its dirty app.txt), a linked worktree and an untracked file for the WIP row's menu.
      local root="$m8_root\\$name" state="C:\\HistqQA\\state\\m8-exit-$name"
      printf '%s' "\$g='C:\\Program Files\\Git\\cmd\\git.exe'; \$r='$root'; \$o=\"\$r\\ops\"; Remove-Item -Recurse -Force \$r, $state -ErrorAction SilentlyContinue; "
      printf '%s' "Expand-Archive -Force C:\\HistqQA\\data\\fx-ops.zip \$r; & \$g -C \$o stash -q; "
      printf '%s' "& \$g -C \$o worktree add -q \"\$r\\ops-w2\" -b qa-wt ff-target 2>&1 | Out-Null; "
      printf '%s' "[IO.File]::WriteAllText(\"\$o\\qa-untracked.txt\", \"qa\`n\"); & \$g -C \$o update-index -q --refresh; "
      exit_m6_seed - ops "$state"
      printf '%s%s; "exit=$LASTEXITCODE"\n' "$m8_launch" "'-HistqStateDir','$state','-HistqOpen','$root\\ops'"
    else
      exit_m8_ps "$name" "$setup" "C:\\HistqQA\\state\\m8-exit-$name" "$flags"
    fi
  done 3< <(exit_m8_clicks)
  echo
  echo "Real GitHub check (plan README: Persistent sign-in, Real GitHub rules, hard gate 4). Only while the user is there"
  echo "  to type the device code (no one there: wait and ask, never skip). Real writes only on Coprimal/histq-deep-demo"
  echo "  PR #2 (reply, resolve, then their clean-up); never a second profile or state folder."
  echo "  R1 (Mac, read only): no pending review of the account on PR #2 and an unresolved thread it can resolve (expect"
  echo "     \"pending reviews 0, unresolved threads the viewer can resolve <n>\" with n >= 1; a pending review: the user"
  echo "     submits or discards it on github.com, never this run):"
  cat <<'GH'
     gh api graphql -f query='query { repository(owner: "Coprimal", name: "histq-deep-demo") { pullRequest(number: 2) { reviews(states: [PENDING], first: 5) { totalCount } reviewThreads(first: 100) { nodes { isResolved viewerCanResolve } } } } }' --jq '.data.repository.pullRequest | "pending reviews \(.reviews.totalCount), unresolved threads the viewer can resolve \([.reviewThreads.nodes[] | select((.isResolved | not) and .viewerCanResolve)] | length)"'
GH
  echo "  R2 (VM, interactive): the sign-in session, started in the background with timeoutSeconds 10800 (phase 6 lost a"
  echo "     device code to a 1-hour timeout):"
  printf '     ps:    %s%s; "exit=$LASTEXITCODE"\n' "$m8_launch" "'-HistqStateDir','$m8_persist\\state','-HistqOpenSettings','\"integrations\"'"
  echo "     Settings opens at Integrations on profile \"QA M8 GitHub\": Disconnect the GitHub account (confirm) -> its row"
  echo "     gone; then this line prints nothing (the token deleted):"
  printf '       %s --timeout 1m -- powershell.exe -NoProfile -Command "cmdkey.exe /list | Select-String -SimpleMatch %s"\n' \
    "$exec" "'$id'"
  echo "     Add Account > GitHub (github.com) > Sign In -> read the code with vmpal_tree and ask the user to type it at"
  echo "     github.com/login/device (never type it into a browser yourself) -> the row shows \"Connected to github.com\""
  echo "     and \"The token is in Windows Credential Manager\" -> close Settings and the window (alt+F4) -> exit=0; the"
  echo "     same cmdkey line then prints the one target Histq/github.$id.github.com (never its value)."
  echo "     Then its crash line (expect no output; pr-real's run deletes this crash.log):"
  printf '       %s --timeout 1m -- powershell.exe -NoProfile -Command ' "$exec"
  printf '"Get-Content %s\\state\\Logs\\crash.log -ErrorAction SilentlyContinue"\n' "$m8_persist"
  local real_index real_name real_setup real_probe real_check real_fields real_rest
  IFS='|' read -r real_index real_name real_setup real_probe real_check real_fields real_rest <<<"$run_real"
  echo "  R3 (VM): the real:2 run on the persistent profile's demo repo, graded by exit-m8 as pr-real (10-17 requests per"
  echo "     open, reply and resolve 2-4 each, the clean-up deleting the reply and unresolving the thread):"
  exit_m8_print_run "$real_index" "$count" "$dir" "$real_name" "$real_setup" "$real_probe" "$real_check" "$real_fields" "$real_rest" |
    sed '1d; s/^/   /'
  echo "  R4 (Mac, read only): the reply gone and the thread unresolved on GitHub (ids from pr-real.json):"
  printf "     python3 -I -c 'import json,re,sys; p=json.load(open(sys.argv[1],encoding=\"utf-8-sig\")); r=str(p.get(\"replyId\")); t=p.get(\"threadNodeId\"); t=t if isinstance(t,str) else \"\"; ok=re.fullmatch(\"[0-9]+\",r) and re.fullmatch(\"[A-Za-z0-9_=-]+\",t); print(r, t) if ok else sys.exit(\"error: replyId or threadNodeId missing or not an id\")' '%s/pr-real.json'\n" "$dir"
  echo "     gh api repos/Coprimal/histq-deep-demo/pulls/comments/<replyId> --silent; echo \"exit \$?\"   (expect HTTP 404, exit 1)"
  cat <<'GH'
     gh api graphql -f query='query { node(id: "<threadNodeId>") { ... on PullRequestReviewThread { isResolved } } }' --jq .data.node.isResolved   (expect false)
GH
  echo
  echo "Cleanup (VM), after the real GitHub check and every fetch, in this order:"
  echo "  C1 crash.log, processes and a token grep of the runs' logs and probe files (prints file names only; expect"
  echo "     only \"scanned\"):"
  printf '     ps:    %s' "Get-ChildItem C:\\HistqQA\\state\\m8-exit-*\\Logs\\crash.log, $m8_persist\\state\\Logs\\crash.log -ErrorAction SilentlyContinue | ForEach-Object { \"crash.log left: \$(\$_.FullName)\" }; "
  printf '%s' "Get-Process Histq, git, histq-askpass, git-credential-manager -ErrorAction SilentlyContinue | ForEach-Object { \"process left: \$(\$_.ProcessName) \$(\$_.Id)\" }; "
  printf '%s' "\$p='(?i:gh[opusr]_[A-Za-z0-9]{8,})|(?i:github_pat_)|(?i:glpat-)|(?i:x-access-token)|\\bBearer\\s+[A-Za-z0-9._~+/=-]|(?i:refresh_token)|histq_stub_fake_token|eyJ[A-Za-z0-9_-]{10,}\\.|ATBB[A-Za-z0-9_=-]{8,}'; "
  printf '%s' "Get-ChildItem -Recurse -File -Force C:\\HistqQA\\state\\m8-exit-*\\Logs, C:\\HistqQA\\state\\m8-exit-*\\Probes, $m8_persist\\state -ErrorAction SilentlyContinue | "
  printf '%s\n' "Where-Object { \$_.FullName -notlike '*\\EBWebView\\*' } | Select-String -CaseSensitive -List -Pattern \$p | ForEach-Object { \"token pattern in: \$(\$_.Path)\" }; 'scanned'"
  echo "  C2 the persistent profile's token: every Credential Manager record of its id (the target, #oauth and any #n or"
  echo "     #oauth#n part) deleted, then no Histq/ target at all (expect deleted lines, then \"no Histq/ target\", exit 0;"
  echo "     \"not clean\" and exit 1 lists what is left: never delete another profile's target without asking):"
  printf '     ps:    %s' "\$id='$id'; \$t=@(cmdkey.exe /list | Select-String -Pattern 'Histq/\\S+' -AllMatches | ForEach-Object { \$_.Matches } | ForEach-Object { \$_.Value } | Where-Object { \$_ -like \"Histq/*.\$id.*\" } | Sort-Object -Unique); "
  printf '%s' "foreach (\$x in \$t) { cmdkey.exe /delete:\$x | Out-Null; \"deleted: \$x (cmdkey exit \$LASTEXITCODE)\" }; "
  printf '%s\n' "\$left=@(cmdkey.exe /list | Select-String -SimpleMatch 'Histq/'); if (\$left.Count -gt 0) { \"not clean: \$(\$left.Count) Histq/ line(s) left\"; \$left | ForEach-Object { \$_.Line.Trim() }; exit 1 }; 'no Histq/ target'; exit 0"
  echo "  C3 folders: any Histq stopped, this run's roots and state folders, the persistent profile, the pr-stub fixture,"
  echo "     the installed build and the phases' leftovers removed, C:\\HistqQA\\persist removed when empty, sshd's state"
  echo "     and du printed (expect sshd: Stopped, Manual, the du line, then clean, exit 0):"
  printf '     ps:    %s' "Get-Process Histq -ErrorAction SilentlyContinue | Stop-Process -Force -PassThru -ErrorAction SilentlyContinue | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue; "
  printf '%s' "\$targets=@('$m8_root', 'C:\\HistqQA\\state\\m8-*', '$m8_persist', 'C:\\HistqQA\\data\\m8-pr-stub', 'C:\\HistqQA\\data\\m8-pr-stub.ps1', 'C:\\HistqQA\\data\\m8-persist.ps1', 'C:\\HistqQA\\builds\\arm64', "
  printf '%s' "'C:\\HistqQA\\exit\\avatars', 'C:\\HistqQA\\exit\\avatars-gl', 'C:\\HistqQA\\exit\\perf-history', 'C:\\HistqQA\\exit\\perf-blame', 'C:\\HistqQA\\exit\\perf-recolour', "
  printf '%s' "'C:\\HistqQA\\m6-exit\\sync', 'C:\\HistqQA\\m6-exit\\toasts', 'C:\\HistqQA\\state\\m6-exit-sync', 'C:\\HistqQA\\state\\m6-exit-toasts', 'C:\\HistqQA\\data\\m19-sync.ps1', 'C:\\HistqQA\\data\\m19-toasts.ps1'); "
  printf '%s' "Remove-Item -Recurse -Force \$targets -ErrorAction SilentlyContinue; "
  printf '%s' "if ((Test-Path C:\\HistqQA\\persist) -and -not (Get-ChildItem -Force C:\\HistqQA\\persist)) { Remove-Item -Force C:\\HistqQA\\persist }; "
  printf '%s' "if (Test-Path C:\\HistqQA\\persist) { 'note: C:\\HistqQA\\persist kept, it holds: ' + ((Get-ChildItem -Force C:\\HistqQA\\persist | ForEach-Object { \$_.Name }) -join ', ') }; "
  printf '%s' "Get-Service sshd -ErrorAction SilentlyContinue | ForEach-Object { \"sshd: \$(\$_.Status), \$(\$_.StartType)\" }; $m8_du; "
  printf '%s\n' "\$left=@(\$targets | Where-Object { Test-Path \$_ } | ForEach-Object { Get-Item \$_ -Force -ErrorAction SilentlyContinue } | ForEach-Object { \$_.FullName }); if (\$left.Count -gt 0) { \"not clean: \$(\$left -join ', ')\"; exit 1 }; 'clean'; exit 0"
  echo "  C4 the build output (README \"Build in the QA VM\"; only after exit-m8 passed and its results are recorded, and only"
  echo "     when no other session builds in $m8_vm): WinVM2's diskUsedGB (vmpal_get_vm) before and after; NuGet's cache"
  echo "     C:\\Build\\Histq\\nuget stays:"
  printf '     ps:    %s\n' "Get-ChildItem -Directory -Recurse -Force C:\\Build\\Histq\\src\\windows -Include bin, obj -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue; Remove-Item -Recurse -Force C:\\Build\\Histq\\out -ErrorAction SilentlyContinue; (Get-ChildItem -Directory C:\\Build\\Histq | ForEach-Object { \$_.Name }) -join ', '"
  echo "  Then rm -rf '$dir-incoming' on the Mac, and tell the user: revoke the Histq grant at"
  echo "  github.com/settings/applications (a local delete does not revoke it); sshd stays installed, Stopped, Manual."
  echo
  exit_m8_manual
}

# exit_m8_probe ident <file> <k=v,...> | refused <file>: the fields a run's JSON must record (true and false as JSON
# booleans, anything else a string), or a refused run's checks (refused true, exit 2, ok not true, every count under
# requests, which must be there, and the top-level request counts 0). Values come from the VM: printed with control
# characters blanked.
exit_m8_probe() {
  { printf '%s\n' "$leak_py"; cat <<'PY'; } | QA_LEAK_PATTERNS="$leak_patterns" python3 -I - "$@"
import json
import sys

kind, path = sys.argv[1], sys.argv[2]
with open(path, "rb") as f:
    raw = decode(f.read())
try:
    probe = json.loads(raw)
except ValueError:
    probe = None
failed = False
MISSING = object()


def v(value):
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def show(value):
    return "missing" if value is MISSING else v(json.dumps(value))


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


def number(value):
    return isinstance(value, int) and not isinstance(value, bool)


if not isinstance(probe, dict):
    check(False, "the file is a JSON object")
    sys.exit(1)
leaks = leak_names(raw)
if kind == "ident":
    for pair in sys.argv[3].split(","):
        key, _, want = pair.partition("=")
        expected = {"true": True, "false": False}.get(want, want)
        got = probe.get(key, MISSING)
        same = got is not MISSING and type(got) is type(expected) and got == expected
        check(same, f"{key} {show(got) if not leaks else '(withheld: a leak)'} is the planned {want}")
elif kind == "refused":
    check(probe.get("refused") is True, "refused true (no hosting stub flag: refused before anything)")
    check(number(probe.get("exit")) and probe.get("exit") == 2, f"exit {show(probe.get('exit', MISSING))} is 2")
    check(probe.get("ok") is not True, "ok not true")
    counts = []

    def walk(value, where):
        if number(value):
            counts.append((where, value))
        elif isinstance(value, dict):
            for key in sorted(value):
                walk(value[key], f"{where}.{key}")
        elif isinstance(value, list):
            for at, item in enumerate(value):
                walk(item, f"{where}[{at}]")

    # Both refusal paths write their requests block (its counts all 0 when nothing was sent).
    check(isinstance(probe.get("requests"), dict), "requests block recorded")
    walk(probe.get("requests"), "requests")
    for key in ("avatarRequests", "webViewRequests", "browserLaunched"):
        if key in probe:
            walk(probe[key], key)
    print(f"INFO  {len(counts)} count(s) recorded")
    nonzero = [f"{v(where)} {value}" for where, value in counts if value != 0]
    check(not nonzero, "zero requests" + (": " + ", ".join(nonzero) if nonzero else ""))
    if not leaks and isinstance(probe.get("error"), str):
        print(f"INFO  error: {v(probe['error'])}")
else:
    print(f"qa-data: unknown exit-m8 probe kind {kind}", file=sys.stderr)
    sys.exit(2)
check(not leaks, "no leak-grep pattern in the file" + (": " + ", ".join(leaks) if leaks else ""))
sys.exit(1 if failed else 0)
PY
}

# exit_m8_check <check> <file> <fields> <spec>: one run's check (see exit_m8_runs); exits 1 on a FAIL.
exit_m8_check() {
  local check="$1" file="$2" fields="$3" spec="$4"
  if [ "$fields" != - ]; then
    exit_m8_probe ident "$file" "$fields" || return 1
  fi
  case "$check" in
    html) check_html "$file" ;;
    html-interactive) check_html "$file" --interactive ;;
    signin) check_signin "$file" ;;
    pr) check_pr "$file" ;;
    avatars) check_avatars "$file" --m8 ;;
    sync) check_sync "$file" "$spec" ;;
    toasts) check_toasts "$file" ;;
    refused) exit_m8_probe refused "$file" ;;
    tool:* | recolour:*) exit_m4_check "$check" "$file" "$spec" ;;
    *) die "unknown exit check '$check'" ;;
  esac
}

exit_m8() {
  [ $# -eq 1 ] || usage
  local dir="$1" expected entry base unknown="" passed=0 failures="" total=0
  local name setup probe check fields rest spec file out
  [ -d "$dir" ] || { echo "qa-data: no such folder: $dir" >&2; exit 2; }
  # Only this plan's files: a stale or misnamed one is never graded (the M4 lesson), so the folder is refused.
  expected="$(exit_m8_expected | tr '\n' ' ')"
  while IFS= read -r entry; do
    base="${entry##*/}"
    if [ "$base" = .DS_Store ]; then
      echo "WARN  ignored: $base"
    elif [ ! -f "$entry" ] || ! has_word "$base" "$expected"; then
      unknown="$unknown $base"
    fi
  done < <(find "$dir" -mindepth 1 -maxdepth 1)
  if [ -n "$unknown" ]; then
    echo "FAIL  not from exit-m8-plan's list (stale or misnamed, never graded):$unknown"
    echo "exit-m8: FAIL, $dir refused: empty it and copy the run's files again (expected: ${expected% })"
    exit 1
  fi
  while IFS='|' read -r name setup probe check fields rest <&3; do
    [ -n "$name" ] || continue
    total=$((total + 1))
    # The first flag's value: the spec a perf run's JSON records (and sync's name).
    spec="${rest#*|}"
    spec="${spec%%|*}"
    file="$dir/$name.json"
    echo "== $name ($name.json, $setup's $probe)"
    if [ ! -f "$file" ]; then
      echo "FAIL  $name: missing $file"
      failures="$failures $name"
      continue
    fi
    # A subshell: a FAIL (exit 1, or die in a checker) ends only this check.
    if out="$( (exit_m8_check "$check" "$file" "$fields" "$spec") 2>&1)"; then
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "PASS  $name"
      passed=$((passed + 1))
    else
      printf '%s\n' "$out" | sed 's/^/  /'
      echo "FAIL  $name"
      failures="$failures $name"
    fi
  done 3< <(exit_m8_runs)
  # Every file of the folder once more: no token text anywhere (each grader also greps its own file).
  total=$((total + 1))
  echo "== leak-grep (every file in $dir)"
  if out="$( (leak_grep "$dir") 2>&1)"; then
    printf '%s\n' "$out" | sed 's/^/  /'
    echo "PASS  leak-grep"
    passed=$((passed + 1))
  else
    printf '%s\n' "$out" | sed 's/^/  /'
    echo "FAIL  leak-grep"
    failures="$failures leak-grep"
  fi
  echo
  if [ -n "$failures" ]; then
    echo "exit-m8: FAIL, $passed of $total passed; failed:$failures"
  else
    echo "exit-m8: PASS, $passed of $total passed"
  fi
  exit_m8_manual
  [ -z "$failures" ]
}

# The M9 exit run (plan 2026-12-15-windows-m9-ai, task 14.1). Every M9 probe run lands in its own state folder
# C:\HistqQA\state\<name>; an AI run's state folder is zipped whole and unzipped as <results-dir>/<name>/ (Probes,
# ai.log, ai-bodies, ai-chat, Logs), every other run's probe file is copied as <results-dir>/<name>.json, as exit-m8's.
m9_root='C:\HistqQA\m9-exit'
m9_out='C:\HistqQA\m9-exit-out'
m9_data="\$HOME/Downloads/HistqQA-data/m9-exit"
m9_canary="\$HOME/Downloads/HistqQA-probes/m9/canary.txt"
m9_build_du="'{0:N0} bytes in C:\\Build\\Histq' -f (Get-ChildItem C:\\Build\\Histq -Recurse -Force -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum"
# Every recursive delete exit-m9-plan prints (not the runners' or vm-install's own): Windows PowerShell 5.1's
# Remove-Item -Recurse can follow a junction or a symlink inside the tree, so a directory goes with cmd's rd /s /q
# (which removes a link inside without entering it), a link itself with rmdir, a file with Remove-Item. Paths may hold
# wildcards (resolved by Get-Item); a missing one is skipped.
m9_rm="function Remove-QaTree([string[]]\$Path) { if (-not \$Path) { return }; foreach (\$i in @(Get-Item -Path \$Path -Force -ErrorAction SilentlyContinue)) { if (-not \$i.PSIsContainer) { Remove-Item -LiteralPath \$i.FullName -Force } elseif (\$i.Attributes -band [IO.FileAttributes]::ReparsePoint) { cmd /c rmdir \"\$(\$i.FullName)\" } else { cmd /c rd /s /q \"\$(\$i.FullName)\" } } }; "
# The files Setup copies into C:\HistqQA\data, made on the Mac in one go (one canary for every canary runner).
m9_copies='fx-ai.zip ai-long-answer.json ai-long-answer-slow.json ai-custom-preferences.json fx-ai-canary.zip fx-ai-askai.zip fx-ai-conflict.zip m9-8-canary.ps1 m9-9-canary.ps1 m9-10-canary.ps1 m9-11-canary.ps1 m9-12-canary.ps1 fx-avatars.zip fx-big-1m.zip fx-deep-file.zip fx-big-file.zip m8-pr-stub.ps1'

# The M9 exit run's probe runs in VM order, fields split at "|" as exit_m8_runs: the name (its state folder
# C:\HistqQA\state\<name>; a runner's is the name the runner gives it), the setup (none: an emptied state folder;
# ai / ai-text: a fresh fx-ai copy, ai-text with the custom provider's preferences; runner:<n>[:text]: the run of
# C:\HistqQA\data\m9-<n>-canary.ps1 named by the rest of the name, with -Text; pr-stub: the pr-stub-repo fixture made
# again with -State on the run's own state folder; graph-other and zip:<fx> as exit-m8's), what is fetched (dir: the
# state folder; else the probe file), the checks (dir runs: graders joined by "+": ai[:<check-ai flags>],
# chat:<case>, canary[:<check-ai-canary flags>]; file runs: exit-m8's and pr-merged, avatars-m9), the planned fields
# (a file run's as exit-m8's; a dir run's its ident, read from its probe by exit_m9_ident: key=value pairs joined by
# ",", options joined by ";"; - none) and the flags as flag|value pairs (a runner takes none: they are in its table).
exit_m9_runs() {
  local stub='-HistqAIStub|YES|-HistqKeychain|memory' ask='-HistqAIChatAsk|What changed recently?'
  local long='-HistqAIStubAnswer|C:\HistqQA\data\ai-long-answer.json'
  local slow='-HistqAIStubAnswer|C:\HistqQA\data\ai-long-answer-slow.json'
  local name check hook options ai='probe=ai.json' chat='probe=ai-chat.json' explain='probe=ai-explain.json'
  # V1 (phase 6): the Settings › AI hooks (load-models graded with phase 6's typed filter b).
  echo "m9-6-test|none|dir|ai|$ai,hook=test,options=,stubMode=YES|$stub|-HistqAI|test"
  echo "m9-6-save-key|none|dir|ai|$ai,hook=save-key,options=,stubMode=YES|$stub|-HistqAI|save-key"
  echo "m9-6-test-error|none|dir|ai|$ai,hook=test,options=,stubMode=error|-HistqAIStub|error|-HistqKeychain|memory|-HistqAI|test"
  echo "m9-6-refused|none|dir|ai|$ai,hook=test,options=,stubMode=none|-HistqKeychain|memory|-HistqAI|test"
  echo "m9-6-load-models|none|dir|ai:--typed b|$ai,hook=load-models,options=,stubMode=YES|$stub|-HistqAI|load-models"
  echo "m9-6-custom-key-origin|none|dir|ai|$ai,hook=custom-key-origin,options=,stubMode=YES|$stub|-HistqAI|custom-key-origin"
  echo "m9-6-custom-key-origin-error|none|dir|ai|$ai,hook=custom-key-origin,options=,stubMode=error|-HistqAIStub|error|-HistqKeychain|memory|-HistqAI|custom-key-origin"
  # V2 (phase 7): the chat on both protocols, the long answer, the scripted stop and the three real stops.
  echo "m9-7-native|ai|dir|chat:native|$chat,provider=openAI,nativeTools=true,answerFileGiven=false,trigger=none|$stub|$ask"
  echo "m9-7-text|ai-text|dir|chat:text|$chat,provider=custom,nativeTools=false,answerFileGiven=false,trigger=none|$stub|$ask"
  echo "m9-7-long|ai|dir|chat:long|$chat,provider=openAI,answerFileGiven=true,trigger=none|$stub|$ask|$long"
  echo "m9-7-scripted|ai|dir|chat:scripted|$chat,answerFileGiven=true,trigger=scripted|$stub|$ask|$long|-HistqAIChatStop|40"
  for check in stop:stop-button tab:tab window:window; do
    echo "m9-7-${check%:*}|ai|dir|chat:${check%:*}|$chat,answerFileGiven=true,trigger=${check#*:}|$stub|$ask|$slow"
  done
  # V3 (phase 8) and the senders of phases 9-12: the canary runners' runs, with their own grade flags. A run's ident
  # is the hook and options its runner gives (a chat run's: the scripted tool, its first tool row's class and the
  # protocol; a Setting card's: the proposed setting).
  for name in explain explain-wip explain-unstaged; do echo "m9-8-$name|runner:8|dir|canary|$explain,hook=$name,options=|-"; done
  for name in close-tab close-window; do
    echo "m9-8-explain-$name|runner:8|dir|canary:--expect-no-send|$explain,hook=explain,options=$name|-"
  done
  for name in cancel close-tab-streaming close-window-streaming; do
    echo "m9-8-explain-$name|runner:8|dir|canary|$explain,hook=explain,options=$name|-"
  done
  # -1 starts on canary-private.txt (excluded), -2 on its other variants (git_grep-2 and git_log-2 on sub/../).
  for name in read_file-1:5:excluded read_file-2:5:windows-form git_show-1:5:excluded git_show-2:5:windows-form \
    git_diff-1:5:excluded git_diff-2:5:windows-form git_grep-1:6:excluded git_grep-2:5:not-root-relative \
    git_log-1:6:excluded git_log-2:6:not-root-relative; do
    check="${name#*:}"
    echo "m9-8-${name%%:*}|runner:8|dir|canary:--expect-calls ${check%:*}|$chat,nativeTools=true,tool=${name%%-*},first=${check#*:}|-"
  done
  # Again with the custom provider (text tools), as phase 8 ran them.
  echo "m9-8-read_file-2-text|runner:8:text|dir|canary:--expect-calls 5|$chat,provider=custom,nativeTools=false,tool=read_file,first=windows-form|-"
  echo "m9-8-git_log-2-text|runner:8:text|dir|canary:--expect-calls 6|$chat,provider=custom,nativeTools=false,tool=git_log,first=not-root-relative|-"
  for name in generate:apply generate-amend:amend\;apply improve-message:apply squash-message:apply pr-describe:apply \
    generate-regenerate:regenerate generate-cancel:cancel; do
    hook="${name%%:*}"
    case "$hook" in generate-*) hook=generate ;; esac
    echo "m9-9-${name%%:*}|runner:9|dir|ai+canary|$ai,hook=$hook,options=${name#*:}|-"
  done
  for name in close-tab close-window; do
    echo "m9-9-generate-$name|runner:9|dir|ai+canary:--expect-no-send|$ai,hook=generate,options=$name|-"
  done
  for name in resolve:resolve:apply resolve-all:resolve-all:apply\;undo explain-conflict:explain-conflict:; do
    options="${name#*:}"
    echo "m9-10-${name%%:*}|runner:10|dir|ai+canary|$ai,hook=${options%%:*},options=${options#*:}|-"
  done
  for name in resolve-close-tab:resolve:close-tab resolve-all-close-tab:resolve-all:close-tab \
    resolve-all-close-window:resolve-all:close-window explain-conflict-close-tab:explain-conflict:close-tab \
    excluded-resolve:resolve:excluded excluded-resolve-all:resolve-all:excluded \
    excluded-explain-conflict:explain-conflict:excluded; do
    options="${name#*:}"
    echo "m9-10-${name%%:*}|runner:10|dir|ai+canary:--expect-no-send|$ai,hook=${options%%:*},options=${options#*:}|-"
  done
  for name in catch-up catch-up-selection; do echo "m9-11-$name|runner:11|dir|ai+canary|$ai,hook=$name,options=|-"; done
  echo "m9-11-catch-up-escape|runner:11|dir|ai+canary:--expect-no-send|$ai,hook=catch-up,options=escape|-"
  echo "m9-11-ask-ai|runner:11|dir|ai+canary:--expect-redacted|$ai,hook=ask-ai,options=|-"
  echo "m9-11-ask-ai-typed|runner:11|dir|ai+canary:--expect-redacted|$ai,hook=ask-ai,options=typed|-"
  for name in general-apply:apply:prune_on_fetch ai-apply:apply:summary_only locked-apply-refused:apply:ssh \
    general-cancel:cancel:prune_on_fetch general-show:show:prune_on_fetch locked-show:show:ssh; do
    options="${name#*:}"
    echo "m9-12-${name%%:*}|runner:12|dir|ai:--setting ${name##*:}+canary|$ai,hook=setting-card,options=${options%%:*},setting=${name##*:}|-"
  done
  # Phase 13: the merged PR (graded --merged, its own state folder), the PR stub runs of every host and the avatars
  # run on fx-avatars (check-avatars without --m8).
  echo "m9-13-github-merged|pr-stub|pr.json|pr-merged|mode=stub,host=github,stubMerged=true,stubPageSeed=false|-HistqGitHubStub|YES|-HistqPRMergeable|merged|-HistqGitHubStubDelay|300|-HistqPrRun|stub"
  local fixture probe fields rest
  while IFS='|' read -r name fixture probe check fields rest; do
    case "$name" in
      github-pr | gitlab-pr | bitbucket-pr | bbdc-pr | azure-pr) echo "m9-13-$name|$fixture|$probe|$check|$fields|$rest" ;;
      avatars) echo "m9-13-$name|$fixture|$probe|avatars-m9|$fields|$rest" ;;
    esac
  done < <(exit_m8_runs)
  # The M4 perf gates with the AI chat bubble shown and no chat running (the probes record both), on the AI stub with
  # memory keys and exit-m8's real avatars on the hosting stub.
  local prep
  while IFS='|' read -r name fixture probe check prep rest; do
    case "$name" in
      tool-history | tool-blame | editor-recolour)
        echo "m9-14-perf-${name#*-}|zip:$fixture|$probe|$check|aiBubbleShown=true,aiChatGenerating=false|$rest|-HistqGitHubStub|YES|-HistqAvatarMode|real|$stub" ;;
    esac
  done < <(exit_m4_runs)
}

# exit_m9_entry <name> <kind>: the run's entry in the results folder.
exit_m9_entry() {
  if [ "$2" = dir ]; then printf '%s\n' "$1"; else printf '%s.json\n' "$1"; fi
}

# exit_m9_needs <name> <setup>: what a run expects and does, beyond Setup.
exit_m9_needs() {
  case "$1" in
    m9-6-refused) echo "no -HistqAIStub: refused before Settings opens (exit 2, zero requests)" ;;
    m9-6-load-models)
      echo "interactive (stays up once loaded): start the ps line in the background; when vmpal_tree shows \"2 models\":"
      echo "         the real clicks of phase 6 (filter b, required: graded check-ai --typed b; provider Custom, base URL"
      echo "         https://user@host refused), then alt+F4" ;;
    m9-6-*) echo "nothing (Settings › AI on a fresh state folder; memory keys)" ;;
    m9-7-text) echo "the custom provider at https://stub.invalid/v1 (ai-custom-preferences.json seeded: text tools)" ;;
    m9-7-stop | m9-7-tab | m9-7-window)
      echo "interactive: start the ps line in the background; once the slow answer streams, the real $(
        case "$1" in m9-7-stop) echo "click on Stop" ;; m9-7-tab) echo "Ctrl+W on the tab" ;; *) echo "alt+F4 on the window" ;; esac
      ) (vmpal_act, focus checked first); the run ends by itself" ;;
    m9-7-*) echo "a fresh fx-ai copy; the answer as gate V2 set it (native tools unless said)" ;;
    m9-8-*) echo "the runner's own fresh fx-ai-canary copy (C:\\HistqQA\\data\\<name>), state folder and flags" ;;
    m9-9-* | m9-11-* | m9-12-*) echo "the runner's own fresh fixture copy and state folder (auto-fetch off)" ;;
    m9-10-*) echo "the runner's own fresh fx-ai-conflict copy (stopped on its conflicts) and state folder" ;;
    m9-13-github-merged) echo "the pr-stub-repo fixture made again with -State on this run's folder (auto-fetch off)" ;;
    m9-13-avatars) echo "an empty avatar cache (the emptied state folder); fx-avatars' agent and co-author commits" ;;
    m9-13-*) echo "the pr-stub-repo fixture made again with -State on this run's folder" ;;
    m9-14-perf-*) echo "the perf fixtures; the bubble shown (default preferences), no chat; real avatars on the stub" ;;
  esac
}

# exit_m9_args <state> <open> <flags>: Histq's arguments for vm-install's -AppArgs, every value quoted for Histq.exe's
# own command line (PowerShell 5's Start-Process splits at spaces).
exit_m9_args() {
  local state="$1" open="$2" flags="$3" args flag value
  args="'-HistqStateDir','$state'"
  [ -z "$open" ] || args="$args,'-HistqOpen','$open'"
  while [ -n "$flags" ]; do
    flag="${flags%%|*}"
    flags="${flags#*|}"
    value="${flags%%|*}"
    if [ "$value" = "$flags" ]; then flags=""; else flags="${flags#*|}"; fi
    args="$args,'$flag','\"$value\"'"
  done
  printf '%s' "$args"
}

# exit_m9_ps <name> <setup> <kind> <flags>: the run's PowerShell line (one argument for -Command).
exit_m9_ps() {
  local name="$1" setup="$2" kind="$3" flags="$4" root="$m9_root\\$1" state="C:\\HistqQA\\state\\$1" open=""
  local git="\$g='C:\\Program Files\\Git\\cmd\\git.exe'; " check
  case "$setup" in
    runner:*)
      check="${name#m9-*-}"
      [ "${setup##*:}" != text ] || check="${check%-text}"
      printf 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m9-%s-canary.ps1 -Check %s%s; $code=$LASTEXITCODE; ' \
        "$(printf '%s' "$setup" | cut -d: -f2)" "$check" "$([ "${setup##*:}" = text ] && printf ' -Text')"
      ;;
    none) printf '%sRemove-QaTree %s; ' "$m9_rm" "$state" ;;
    ai | ai-text)
      printf '%s%s$r='"'"'%s'"'"'; Remove-QaTree $r, %s; ' "$m9_rm" "$git" "$root" "$state"
      printf 'Expand-Archive -Force C:\\HistqQA\\data\\fx-ai.zip $r; & $g -C "$r\\ai" update-index -q --refresh; '
      if [ "$setup" = ai-text ]; then
        printf 'New-Item -ItemType Directory -Force %s | Out-Null; ' "$state"
        printf "[IO.File]::WriteAllText('%s\\\\preferences.json', [IO.File]::ReadAllText('C:\\\\HistqQA\\\\data\\\\ai-custom-preferences.json')); " "$state"
      fi
      open="$root\\ai" ;;
    pr-stub)
      printf '& C:\\HistqQA\\data\\m8-pr-stub.ps1 -Force -State %s | Select-Object -Last 1; ' "$state"
      open="$m8_demo" ;;
    graph-other)
      printf '%s$r='"'"'%s'"'"'; Remove-QaTree $r, %s; ' "$m9_rm" "$root" "$state"
      printf 'Expand-Archive -Force C:\\HistqQA\\data\\fx-avatars.zip $r; '
      open="$root\\avatars" ;;
    zip:*)
      # An unzipped fixture's index holds stale stat data: refreshed before the timing (plan README).
      printf '%s%s$r='"'"'%s'"'"'; Remove-QaTree $r, %s; ' "$m9_rm" "$git" "$root" "$state"
      printf 'Expand-Archive -Force C:\\HistqQA\\data\\fx-%s.zip $r; & $g -C "$r\\%s" update-index -q --refresh; ' \
        "${setup#zip:}" "${setup#zip:}"
      open="$root\\${setup#zip:}" ;;
    *) die "unknown exit-m9 setup '$setup'" ;;
  esac
  case "$setup" in
    runner:*) ;;
    *) printf '%s%s; $code=$LASTEXITCODE; ' "$m8_launch" "$(exit_m9_args "$state" "$open" "$flags")" ;;
  esac
  if [ "$kind" = dir ]; then
    printf 'New-Item -ItemType Directory -Force %s | Out-Null; ' "$m9_out"
    printf 'Compress-Archive -Force -Path %s\\* -DestinationPath %s\\%s.zip; ' "$state" "$m9_out" "$name"
  fi
  printf '"exit=$code"\n'
}

# exit_m9_grader <check> <path> <canary>: the stand-alone grader line(s) of a run, joined by " && ".
exit_m9_grader() {
  local checks="$1" path="$2" canary="$3" spec line="" one
  case "$checks" in
    pr | toasts) printf "windows/scripts/qa-data.sh check-%s '%s'\n" "$checks" "$path"; return ;;
    pr-merged) printf "windows/scripts/qa-data.sh check-pr '%s' --merged\n" "$path"; return ;;
    avatars-m9) printf "windows/scripts/qa-data.sh check-avatars '%s'\n" "$path"; return ;;
    tool:*) printf "windows/scripts/qa-data.sh check-tool '%s' %s\n" "$path" "${checks#tool:}"; return ;;
    recolour:*) printf '(graded only by exit-m9: the recolour median <= %s ms, as exit-m4 grades it)\n' "${checks#recolour:}"; return ;;
  esac
  while [ -n "$checks" ]; do
    spec="${checks%%+*}"
    if [ "$spec" = "$checks" ]; then checks=""; else checks="${checks#*+}"; fi
    case "$spec" in
      ai) one="check-ai '$path'" ;;
      ai:*) one="check-ai '$path' ${spec#ai:}" ;;
      chat:*) one="check-ai-chat '$path' --case ${spec#chat:}" ;;
      canary) one="check-ai-canary '$path' \"$canary\"" ;;
      canary:*) one="check-ai-canary '$path' \"$canary\" ${spec#canary:}" ;;
      *) die "unknown exit-m9 check '$spec'" ;;
    esac
    line="${line:+$line && }windows/scripts/qa-data.sh $one"
  done
  printf '%s\n' "$line"
}

# exit_m9_fetch <dir> <entry> <zip>: the fetch line of a zipped state folder ($m9_out\<zip>.zip unzipped as
# <dir>/<entry>/). PowerShell 5's Compress-Archive writes "\" in member names: unzip turns them into folders (and warns:
# status 1).
exit_m9_fetch() {
  printf "rm -rf '%s/%s' '%s-incoming/%s.zip' && \"\$VMPAL\" --cli cp '%s:%s\\\\%s.zip' '%s-incoming/' && mkdir '%s/%s' && { unzip -q '%s-incoming/%s.zip' -d '%s/%s' 2>/dev/null; [ \$? -le 1 ]; }\n" \
    "$1" "$2" "$1" "$3" "$m8_vm" "$m9_out" "$3" "$1" "$1" "$2" "$1" "$3" "$1" "$2"
}

# exit_m9_print_run <index> <count> <dir> <name> <setup> <kind> <check> <fields> <flags>: one run's lines (header, needs,
# ps, fetch, crash, check: the order exit-m8-plan's are read in).
exit_m9_print_run() {
  local index="$1" count="$2" dir="$3" name="$4" setup="$5" kind="$6" check="$7" fields="$8" flags="$9"
  local state="C:\\HistqQA\\state\\$name" grader
  echo
  [ "$fields" = - ] && fields="none"
  echo "[$index/$count] $name  ($setup, $kind, check $check, fields $fields)"
  echo "  needs: $(exit_m9_needs "$name" "$setup")"
  printf '  ps:    '
  exit_m9_ps "$name" "$setup" "$kind" "$flags"
  if [ "$kind" = dir ]; then
    printf '  fetch: '
    exit_m9_fetch "$dir" "$name" "$name"
  else
    printf "  fetch: rm -f '%s/%s.json' '%s-incoming/%s' && \"\$VMPAL\" --cli cp '%s:%s\\\\Probes\\\\%s' '%s-incoming/' && mv '%s-incoming/%s' '%s/%s.json'\n" \
      "$dir" "$name" "$dir" "$kind" "$m8_vm" "$state" "$kind" "$dir" "$dir" "$kind" "$dir" "$name"
  fi
  printf '  crash: "$VMPAL" --cli exec "%s" --timeout 1m -- powershell.exe -NoProfile -Command ' "$m8_vm"
  printf '"Get-Content %s\\Logs\\crash.log -ErrorAction SilentlyContinue"\n' "$state"
  grader="$(exit_m9_grader "$check" "$dir/$(exit_m9_entry "$name" "$kind")" "$m9_canary")"
  echo "  check: $grader"
}

# The real-click sessions (no probe; each window stays up until it is closed): name|fixture zip|folder|preferences|flags.
# Phase 6's clicks are in m9-6-load-models' run and phase 7's in m9-7-stop, -tab and -window (graded probes). Each
# session's state folder C:\HistqQA\state\m9-<name> (its ai.log, ai-bodies, ai-chat, Probes, Logs, preferences.json
# and session.json, never EBWebView) is zipped to $m9_out\m9-<name>.zip and fetched as <results-dir>/<name>/, so
# exit-m9's whole-run canary scans its captures too. All but click-pr must send an AI request (--click; click-pr's
# --click-any).
exit_m9_clicks() {
  cat <<'CLICKS'
click-explain|fx-ai-canary.zip|ai-canary|{"autoFetchMinutes":0}|-HistqGitHubStub|YES
click-conflict|fx-ai-conflict.zip|ai-conflict|{"autoFetchMinutes":0}|-
click-catch-up|fx-ai-canary.zip|ai-canary|{"autoFetchMinutes":0,"aiCatchUpWarnTokens":10}|-
click-ask-ai|fx-ai-askai.zip|ai-askai|{"autoFetchMinutes":0}|-
click-settings|fx-ai-canary.zip|ai-canary|{"autoFetchMinutes":0,"pruneOnFetch":false}|-HistqAIStubTool|propose_setting_change {\"setting\":\"prune_on_fetch\",\"value\":\"on\"};propose_setting_change {\"setting\":\"ssh\",\"value\":\"on\"}
click-pr|pr-stub|-|-|-HistqGitHubStub|YES|-HistqPRMergeable|merged|-HistqGitHubStubDelay|300
CLICKS
}

# The checks exit-m9 does not do: the build, Mac, interactive and VM-side items of phase 14's Phase verify, and the
# real clicks and user-run checks the phases left.
exit_m9_manual() {
  cat <<'NOTE'
Not checked here (phase 14's Phase verify; record each in its ## Results):
  (1) Tests: the MAC chain on the Mac, and VMBUILD (Setup: vm-build.sh -Arch both -Test) with Histq.Core.Tests and
    Histq.Platform.Tests natively on ARM64, 0 failed (record both counts): every ported AI suite.
  (2) BRIDGE on the committed fixture (the VM's chat files are graded by check-ai-chat's fixture-bridge --any here):
    swift run --package-path windows/tools/FixtureBridge fixture-bridge check-ai-chat windows/tests/Histq.Core.Tests/Fixtures/windows-ai-chat.json
  (3) Real clicks (the sessions above; vmpal_tree before every click, mask on for clicks and typing; vm-install stops
    every running Histq: close a session's window before the next line):
    m9-6-load-models' run (phase 6): Loaded models "2 models" -> filter b puts stub-model-b first; provider Custom ->
      its details in the same frame; base URL https://user@host -> "Do not put a username or password in the base URL.
      Use the API key field instead." (exit-m9 grades it with check-ai --typed b: a run without b typed in the filter
      fails, so type b).
    m9-7-stop, m9-7-tab, m9-7-window (phase 7): Stop, Ctrl+W, alt+F4 during the slow answer (graded: last stub chunk
      <= 100 ms after the click; the chat saved with the question).
    click-explain (phases 8 and 9): branch main > AI > Add to AI Chat (the toast "main has no base branch to compare
      with."); a commit row > AI > Add to AI Chat (chip + quick actions); the commit card's Explain (the chat in the
      click's frame, tool row, answer with a code card); a commit file row > AI > Explain; the header AI Chat toggle
      (opens and closes the card in the same frame; hidden with Show AI features off, back when on); Generate Message
      -> Enter applies summary and description, no commit runs; Create Pull Request from origin/pr-notes -> Generate
      -> Enter applies title and description, the form stays (Create not run); Interactive Rebase from HEAD~1, row 2
      Reword -> Improve (top-right of the editor) -> Apply; cancel the rebase.
    click-conflict (phase 10): shared.txt -> Suggest Resolution -> Apply (conflict 1's Output only, not saved) -> Undo
      AI; a restored (narrow) window: icon-only AI buttons, "conflict k of N", "N unresolved" and both arrows inside.
    click-catch-up (phase 11): Catch Up From Here on "Document how to run it" -> the warning above 10 tokens and "Send
      Anyway"; untick origin/pr-notes -> the estimate drops; Send Anyway -> the chat answers.
    click-ask-ai (phase 11): commit in the commit box -> "Commit failed" toast with ghp_[redacted] -> Ask AI's tooltip
      -> the chat answers; the toast stays.
    click-settings (phase 12): ask anything -> the Prune on fetch card (Off -> On) and the locked SSH card; Apply ->
      "Applied", preferences.json "pruneOnFetch": true; Open in Settings -> the SSH pane; Show in Settings -> General
      with the row flashed.
    click-pr (phase 13): origin/feature > Copy > Branch Name -> Get-Clipboard prints feature; PR #1's merged box ->
      Delete branch menu and its confirmation (cancel); Settings > Profiles > Add -> tab on Profile 1 -> Add Worktree
      -> Open in New Tab: the Profile 1 chip inherited; the description's reaction button centered in its row.
  (4) User-run, not part of this run (each phase's Follow-ups): the 100 % display-scale checks (the VM runs at 200 %),
    the PR merge box's Resolve with AI and the PR header AI menu (M11).
  (5) No crash.log: every run's crash line (exit-m9 also fails a fetched state folder holding Logs/crash.log, the
    real-click sessions' too) and Cleanup C1; no key form in any log, probe JSON, ai.log or capture (exit-m9's
    leak-grep, the graders and C1). The real-click sessions' captures (fetched as <results-dir>/click-*/) are in
    exit-m9's canary-whole-run: the canary and its partial markers raw, JSON-escaped or base64, no body lost, the bodies
    numbered 1..the session's ai.log stub requests (their nonStub is not logged: no probe), at least one request in each
    AI session (click-pr may send none).
  (6) VM cleaned: du of C:\HistqQA and C:\Build\Histq before (Setup) and after (C3, C4); the bin / obj build output
    removed with the VM's diskUsedGB before and after (C4); cmdkey /list with no Histq/ target at all (C2); sshd
    Stopped, Manual (C3); the lock released and the VM stopped if this session started it (C5).
NOTE
}

exit_m9_plan() {
  [ $# -le 1 ] || usage
  local dir="${1-$HOME/Downloads/HistqQA-probes/m9/exit}" count index=0
  while [ "${dir%/}" != "$dir" ]; do dir="${dir%/}"; done
  case "$dir" in
    "" | "${HOME%/}" | *"'"*)
      echo "qa-data: refused results folder '${1-}': empty, /, \$HOME or holding a single quote (its rm lines are run as printed)" >&2
      exit 2 ;;
  esac
  local name setup kind check fields rest entries probes
  count="$(exit_m9_runs | grep -c .)"
  echo "M9 exit run: $count probe runs in $m8_vm on the vm-build.sh build (plan README: VM chain; phase 14's Phase"
  echo "  verify), then:"
  echo "  windows/scripts/qa-data.sh exit-m9 $dir"
  echo "  (canary $m9_canary, fixtures $m9_data; --canary <file> / --fixtures <dir> for others)."
  echo "Each run: its \"ps\" line is one PowerShell argument, given as is (no Mac shell quoting) to $m8_vm's vmpal_exec:"
  echo "  command powershell.exe, args -NoProfile -ExecutionPolicy Bypass -Command <ps>, timeoutSeconds 1800 (10800 for an"
  echo "  interactive run; or saved as an ASCII .ps1 in C:\\HistqQA\\data and run with -File). It empties"
  echo "  the run's fixture copy and state folder (C:\\HistqQA\\state\\<name>), runs the build and prints exit=<Histq's code>"
  echo "  (0 expected; 2 for m9-6-refused); an AI run's state folder is zipped to $m9_out\\<name>.zip. Then its"
  echo "  \"fetch\" line (results in <results-dir>/<name>/ or <name>.json), its \"crash\" line (expect no output) and its"
  echo "  \"check\" line, which grades it alone. Interactive runs (needs: ...) start in the background."
  entries=""
  while IFS='|' read -r name setup kind rest; do
    [ -n "$name" ] && entries="$entries $(exit_m9_entry "$name" "$kind")"
  done < <(exit_m9_runs)
  entries="$entries $(exit_m9_clicks | cut -d'|' -f1 | tr '\n' ' ')"
  entries="${entries% }"
  probes=$(exit_m9_runs | awk -F'|' '$3 != "dir" { print $3 }' | sort -u | tr '\n' ' ')
  echo "  First: mkdir -p '$dir' '$dir-incoming' && (cd '$dir' && rm -rf$entries) && (cd '$dir-incoming' && rm -f ${probes% }) &&"
  echo "    find '$dir-incoming' -maxdepth 1 \\( -name 'm9-*.zip' -o -name 'm9-hashes.txt' \\) -delete"
  echo
  echo "Setup, in this order:"
  echo "  S1 lock (Mac; fails when it is held: wait and re-check about every 20 minutes, never take it over; add"
  echo "     started_vm=$m8_vm when this session starts the VM):"
  echo "     ( set -C; mkdir -p ~/.vmpal-locks; printf 'project=Histq\\nsession=%s\\nstarted=%s\\npurpose=M9 exit\\n' \"<this session>\" \"\$(date -u +%Y-%m-%dT%H:%M:%SZ)\" > ~/.vmpal-locks/windows.lock )"
  echo "  S2 status: \"\$VMPAL\" --cli status \"$m8_vm\" -> running and free (stopped: vmpal_start_vm, then wait for VMPal"
  echo "     Tools; busy: wait, never take it)."
  echo "  S3 du before, and the VM emptied of earlier M9 runs (before the copy: the runners' copies match C:\\HistqQA\\data\\m9-*):"
  printf '     ps:    %s; %s; ' "$m8_du" "$m9_build_du"
  printf '%s' "Get-Process Histq -ErrorAction SilentlyContinue | Stop-Process -Force -PassThru -ErrorAction SilentlyContinue | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue; "
  printf '%s' "${m9_rm}Remove-QaTree $m9_root, $m9_out, C:\\HistqQA\\state\\m9-*, C:\\HistqQA\\data\\m9-*, C:\\HistqQA\\data\\fx-ai*.zip, C:\\HistqQA\\data\\ai-*.json, C:\\HistqQA\\data\\ai-canary-tools.txt, C:\\HistqQA\\data\\m8-pr-stub, C:\\HistqQA\\data\\m8-pr-stub.ps1, (Join-Path \$env:APPDATA 'Histq\\Logs\\crash.log'); "
  printf '%s\n' "New-Item -ItemType Directory -Force C:\\HistqQA\\data, C:\\HistqQA\\state | Out-Null; 'emptied'"
  echo "  S4 build (Mac; VMBUILD, only when no other session builds or measures in $m8_vm): bash windows/scripts/vm-build.sh"
  echo "     -Arch both -Test -> C:\\Build\\Histq\\out\\arm64 (app\\Histq.exe, vm-install.ps1), Core and Platform 0 failed."
  echo "  S5 fixtures (Mac), in one go: one ai-fixture --canary --conflict writes $m9_canary and every canary zip and"
  echo "     runner (m9-8 ... m9-12) together, so the whole run pairs with ONE canary file (never mix older copies):"
  echo "     mkdir -p \"$m9_data\" && windows/scripts/qa-data.sh ai-fixture --canary --conflict \"$m9_data\" &&"
  echo "     windows/scripts/qa-data.sh fixtures \"$m9_data\" avatars && windows/scripts/qa-data.sh perf-fixtures \"$m9_data\" &&"
  echo "     windows/scripts/qa-data.sh pr-stub-repo > \"$m9_data/m8-pr-stub.ps1\""
  echo "     (ai-fixture rewrites every AI file; perf-fixtures keeps a perf zip already there: their contents are fixed.)"
  echo "     Paired (expect three \"paired\"; the canary is never printed; the canary file must be one HISTQ_CANARY_<32 hex>"
  echo "     line and nothing else, as an empty pattern file would match anything; exit-m9's canary-pairing row checks it again):"
  echo "     c=\"$m9_canary\"; if [ -s \"\$c\" ] && [ \"\$(grep -cxE 'HISTQ_CANARY_[0-9a-f]{32}' \"\$c\")\" = 1 ] && ! grep -qvxE 'HISTQ_CANARY_[0-9a-f]{32}' \"\$c\"; then for z in fx-ai-canary:ai-canary fx-ai-askai:ai-askai fx-ai-conflict:ai-conflict; do unzip -p \"$m9_data/\${z%%:*}.zip\" \"\${z#*:}/canary-private.txt\" | grep -qF -f \"\$c\" && echo \"paired \${z%%:*}\" || echo \"NOT paired \${z%%:*}\"; done; else echo \"NOT paired: \$c is not one HISTQ_CANARY_<32 hex> line\"; fi"
  echo "  S6 copy (Mac -> VM): for f in $m9_copies; do \"\$VMPAL\" --cli cp \"$m9_data/\$f\" '$m8_vm:C:\\HistqQA\\data' || break; done"
  echo "  S7 the copies checked, the build installed for the runners (C:\\HistqQA\\builds\\arm64), the Histq/ credentials"
  echo "     listed (expect \"cmdkey: n line(s)\" and no \"credential:\" line; a cmdkey failure or a list without its"
  echo "     \"Currently stored credentials\" header throws), the copies' SHA-256 (also written to $m9_out\\m9-hashes.txt for"
  echo "     S8), then setup: ready:"
  printf '     ps:    %s' "\$g='C:\\Program Files\\Git\\cmd\\git.exe'; \$b='C:\\Build\\Histq\\out\\arm64'; \$f=@('$(printf '%s' "$m9_copies" | sed "s/ /', '/g")'); "
  printf '%s' "foreach (\$z in \$f) { if (-not (Test-Path \"C:\\HistqQA\\data\\\$z\")) { throw \"missing C:\\HistqQA\\data\\\$z (S5, S6)\" } }; "
  printf '%s' "if (-not (Test-Path \$g)) { throw \"no git at \$g\" }; "
  printf '%s' "if (-not (Test-Path \"\$b\\vm-install.ps1\") -or -not (Test-Path \"\$b\\app\\Histq.exe\")) { throw \"no build at \$b (vm-build.sh)\" }; "
  printf '%s' "& \$b\\vm-install.ps1 -Folder \$b | Select-Object -Last 1; if (-not (Test-Path C:\\HistqQA\\builds\\arm64\\Histq.exe)) { throw 'not installed in C:\\HistqQA\\builds\\arm64' }; "
  printf '%s' "\$ck=@(cmdkey.exe /list); \$ckExit=\$LASTEXITCODE; if (\$ckExit -ne 0 -or -not (\$ck -match 'Currently stored credentials')) { throw \"cmdkey /list failed or printed no credential list (exit \$ckExit, \$(\$ck.Count) line(s))\" }; "
  printf '%s' "\"cmdkey: \$(\$ck.Count) line(s)\"; \$ck | Select-String -SimpleMatch 'Histq/' | ForEach-Object { 'credential: ' + \$_.Line.Trim() }; "
  printf '%s' "\$h=@(foreach (\$z in \$f) { (Get-FileHash -Algorithm SHA256 \"C:\\HistqQA\\data\\\$z\").Hash.ToLower() + '  ' + \$z }); \$h; "
  printf '%s\n' "New-Item -ItemType Directory -Force $m9_out | Out-Null; [IO.File]::WriteAllLines('$m9_out\\m9-hashes.txt', [string[]]\$h); 'setup: ready'"
  echo "  S8 (Mac) the VM's hashes fetched and compared with the Mac's (expect \"hashes: same\"; diff prints any other line):"
  echo "     rm -f '$dir-incoming/m9-hashes.txt' && \"\$VMPAL\" --cli cp '$m8_vm:$m9_out\\m9-hashes.txt' '$dir-incoming/' &&"
  echo "     diff <(cd \"$m9_data\" && shasum -a 256 $m9_copies) <(tr -d '\\r' < '$dir-incoming/m9-hashes.txt') && echo 'hashes: same'"
  while IFS='|' read -r name setup kind check fields rest <&3; do
    [ -n "$name" ] || continue
    index=$((index + 1))
    exit_m9_print_run "$index" "$count" "$dir" "$name" "$setup" "$kind" "$check" "$fields" "$rest"
  done 3< <(exit_m9_runs)
  echo
  echo "Real clicks (item (3) below), after the probe runs: one \"ps\" line per session, started in the background with"
  echo "  timeoutSeconds 10800 (it ends when the window closes; close it before the next line). click-settings holds \\\" in"
  echo "  its -HistqAIStubTool value: run it from an ASCII .ps1 in C:\\HistqQA\\data with -File, as phase 12 did. Once the"
  echo "  window is closed the line zips the session's state folder (no EBWebView) to $m9_out\\m9-<name>.zip; then its"
  echo "  \"fetch\" line (exit-m9 grades <results-dir>/<name>/: its crash.log and its captures in the whole-run canary):"
  local zip folder prefs flags state root
  while IFS='|' read -r name zip folder prefs flags <&3; do
    [ -n "$name" ] || continue
    [ "$flags" = - ] && flags=""
    state="C:\\HistqQA\\state\\m9-$name"
    root="$m9_root\\$name"
    printf '  %-16s ' "$name:"
    if [ "$zip" = pr-stub ]; then
      printf '& C:\\HistqQA\\data\\m8-pr-stub.ps1 -Force -State %s | Select-Object -Last 1; ' "$state"
      printf '%s%s; $code=$LASTEXITCODE; ' "$m8_launch" "$(exit_m9_args "$state" "$m8_demo" "-HistqAIStub|YES|-HistqKeychain|memory|$flags")"
    else
      printf '%s' "${m9_rm}\$g='C:\\Program Files\\Git\\cmd\\git.exe'; \$r='$root'; Remove-QaTree \$r, $state; "
      printf '%s' "Expand-Archive -Force C:\\HistqQA\\data\\$zip \$r; & \$g -C \"\$r\\$folder\" update-index -q --refresh; "
      printf '%s' "New-Item -ItemType Directory -Force $state | Out-Null; [IO.File]::WriteAllText('$state\\preferences.json', '$prefs'); "
      printf '%s%s; $code=$LASTEXITCODE; ' "$m8_launch" "$(exit_m9_args "$state" "$root\\$folder" "-HistqAIStub|YES|-HistqKeychain|memory${flags:+|$flags}")"
    fi
    printf '%s' "New-Item -ItemType Directory -Force $m9_out | Out-Null; \$i=@('Probes', 'Logs', 'ai-bodies', 'ai-chat', 'ai.log', 'preferences.json', 'session.json' | ForEach-Object { Join-Path '$state' \$_ } | Where-Object { Test-Path \$_ }); "
    printf '%s\n' "if (\$i.Count -gt 0) { Compress-Archive -Force -Path \$i -DestinationPath $m9_out\\m9-$name.zip } else { 'nothing to zip in $state' }; \"exit=\$code\""
    printf '  %-16s fetch: ' ""
    exit_m9_fetch "$dir" "$name" "m9-$name"
  done 3< <(exit_m9_clicks)
  echo
  echo "Cleanup (VM), after every fetch (the real-click sessions' too), in this order:"
  echo "  C1 crash.log, processes and a key and token grep of the runs' logs, probes, chats and captures (prints file"
  echo "     names only; expect only \"scanned\"):"
  printf '     ps:    %s' "Get-ChildItem C:\\HistqQA\\state\\m9-*\\Logs\\crash.log -ErrorAction SilentlyContinue | ForEach-Object { \"crash.log left: \$(\$_.FullName)\" }; "
  printf '%s' "Get-Process Histq, git, histq-askpass, git-credential-manager -ErrorAction SilentlyContinue | ForEach-Object { \"process left: \$(\$_.ProcessName) \$(\$_.Id)\" }; "
  printf '%s' "\$p='(?i:gh[opusr]_[A-Za-z0-9]{8,})|(?i:github_pat_)|(?i:glpat-)|(?i:x-access-token)|\\bBearer\\s+[A-Za-z0-9._~+/=-]|(?i:refresh_token)|histq_stub_fake_token|eyJ[A-Za-z0-9_-]{10,}\\.|ATBB[A-Za-z0-9_=-]{8,}|(?<![A-Za-z0-9])sk-[A-Za-z0-9_-]{16,}|sk-ant-|(?<![A-Za-z0-9])xai-[A-Za-z0-9]{16,}|AIza[0-9A-Za-z_-]{30,}|histq_ai_stub_fake_key'; "
  printf '%s' "Get-ChildItem -Recurse -File -Force C:\\HistqQA\\state\\m9-* -Include *.json, *.log -ErrorAction SilentlyContinue | "
  printf '%s\n' "Where-Object { \$_.FullName -notlike '*\\EBWebView\\*' } | Select-String -CaseSensitive -List -Pattern \$p | ForEach-Object { \"key or token pattern in: \$(\$_.Path)\" }; 'scanned'"
  echo "  C2 Credential Manager: no Histq/ target at all (no AI key, no stub token; expect \"cmdkey: n line(s)\", then \"no"
  echo "     Histq/ target\", exit 0; \"not clean\" and exit 1 lists what is left: never delete a target without asking;"
  echo "     \"cmdkey failed\" and exit 1 when cmdkey fails or prints no \"Currently stored credentials\" list):"
  printf '     ps:    %s' "\$all=@(cmdkey.exe /list); \$ckExit=\$LASTEXITCODE; if (\$ckExit -ne 0 -or -not (\$all -match 'Currently stored credentials')) { \"cmdkey failed: exit \$ckExit, \$(\$all.Count) line(s)\"; exit 1 }; "
  printf '%s\n' "\"cmdkey: \$(\$all.Count) line(s)\"; \$left=@(\$all | Select-String -SimpleMatch 'Histq/'); if (\$left.Count -gt 0) { \"not clean: \$(\$left.Count) Histq/ line(s) left\"; \$left | ForEach-Object { \$_.Line.Trim() }; exit 1 }; 'no Histq/ target'; exit 0"
  echo "  C3 folders: any Histq stopped; the runs' state folders (their ai-bodies too), fixture copies, zips, the copied"
  echo "     fixtures and runners, the pr-stub fixture and the installed build removed; sshd's state and du after (expect"
  echo "     sshd: Stopped, Manual (an absent sshd is a FAIL), both du lines, then clean, exit 0; exit 1 when anything is left or"
  echo "     sshd is running or not on manual start):"
  printf '     ps:    %s' "Get-Process Histq -ErrorAction SilentlyContinue | Stop-Process -Force -PassThru -ErrorAction SilentlyContinue | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue; "
  printf '%s' "\$targets=@('$m9_root', '$m9_out', 'C:\\HistqQA\\state\\m9-*', 'C:\\HistqQA\\data\\m9-*', 'C:\\HistqQA\\data\\fx-ai*.zip', 'C:\\HistqQA\\data\\ai-*.json', 'C:\\HistqQA\\data\\ai-canary-tools.txt', "
  printf '%s' "'C:\\HistqQA\\data\\fx-avatars.zip', 'C:\\HistqQA\\data\\fx-big-1m.zip', 'C:\\HistqQA\\data\\fx-deep-file.zip', 'C:\\HistqQA\\data\\fx-big-file.zip', 'C:\\HistqQA\\data\\m8-pr-stub', 'C:\\HistqQA\\data\\m8-pr-stub.ps1', 'C:\\HistqQA\\builds\\arm64'); "
  printf '%s' "${m9_rm}Remove-QaTree \$targets; "
  printf '%s' "\$sv=Get-Service sshd -ErrorAction SilentlyContinue; \$sshdBad=\$false; if (\$sv) { \"sshd: \$(\$sv.Status), \$(\$sv.StartType)\"; \$sshdBad=(\$sv.Status -ne 'Stopped' -or \$sv.StartType -ne 'Manual') } else { 'sshd: absent (expected installed, Stopped, Manual)'; \$sshdBad=\$true }; $m8_du; $m9_build_du; "
  printf '%s\n' "\$left=@(\$targets | Where-Object { Test-Path \$_ } | ForEach-Object { Get-Item \$_ -Force -ErrorAction SilentlyContinue } | ForEach-Object { \$_.FullName }); if (\$left.Count -gt 0) { \"not clean: \$(\$left -join ', ')\"; exit 1 }; if (\$sshdBad) { 'not clean: sshd is not Stopped, Manual'; exit 1 }; 'clean'; exit 0"
  echo "  C4 the build output (only after exit-m9 passed and its results are recorded, and only when no other session"
  echo "     builds in $m8_vm): the VM's diskUsedGB (vmpal_get_vm) before and after; the package caches under"
  echo "     C:\\Build\\Histq (nuget and the others) stay:"
  printf '     ps:    %s\n' "${m9_rm}Remove-QaTree @(Get-ChildItem -Directory -Recurse -Force C:\\Build\\Histq\\src\\windows -Include bin, obj -ErrorAction SilentlyContinue | ForEach-Object { \$_.FullName }); Remove-QaTree C:\\Build\\Histq\\out; $m9_build_du; (Get-ChildItem -Directory C:\\Build\\Histq | ForEach-Object { \$_.Name }) -join ', '"
  echo "  C5 (Mac) the lock released (rm ~/.vmpal-locks/windows.lock) and the VM stopped (vmpal_stop_vm, not force) if"
  echo "     this session started it; rm -rf '$dir-incoming'; once the numbers are recorded, the captures go too (they"
  echo "     never leave the QA machines for good): find '$dir' -maxdepth 2 -name 'ai-bodies*' -prune -exec rm -rf {} +"
  echo
  exit_m9_manual
}

# exit_m9_pairing <fixtures-dir> <canary-file> [<zip>:<folder>...]: the canary pairs with the copied fixtures: each
# canary zip's canary-private.txt holds it (default: exit-m9's three zips). Never prints it.
exit_m9_pairing() {
  python3 -I - "$@" <<'PY'
import os
import re
import sys
import zipfile

fixtures, canary_path = sys.argv[1], sys.argv[2]
failed = False


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


try:
    with open(canary_path, "rb") as f:
        canary = f.read().decode("utf-8", errors="replace").strip()
except OSError as error:
    canary = ""
    check(False, f"the canary file read ({type(error).__name__})")
check(re.fullmatch(r"HISTQ_CANARY_[0-9a-f]{32}", canary) is not None, "the canary file holds HISTQ_CANARY_<32 hex>")
pairs = [tuple(pair.split(":", 1)) for pair in sys.argv[3:]] or [
    ("fx-ai-canary.zip", "ai-canary"), ("fx-ai-askai.zip", "ai-askai"), ("fx-ai-conflict.zip", "ai-conflict")]
for zip_name, folder in pairs:
    path = os.path.join(fixtures, zip_name)
    held = False
    try:
        with zipfile.ZipFile(path) as archive:
            held = bool(canary) and canary.encode() in archive.read(f"{folder}/canary-private.txt")
    except (OSError, KeyError, zipfile.BadZipFile) as error:
        print(f"INFO  {zip_name}: not read ({type(error).__name__})")
    check(held, f"{zip_name}'s {folder}/canary-private.txt holds this canary (one ai-fixture --canary"
          f"{'' if sys.argv[3:] else ' --conflict'} run)")
sys.exit(1 if failed else 0)
PY
}

# exit_m9_ident <run-folder> <ident>: the AI run's probe is the planned run's (exit_m8_probe ident's role for a dir run):
# probe (the file: Probes/<name>, <name> or "Probes\<name>"), then each key against the probe: hook, stubMode, provider
# (strings, none when missing or null), nativeTools, answerFileGiven (true, false or none), options (the options as a
# set, ";" between; empty for none), setting (proposal.id), trigger (stop.trigger) and a chat's first tool row: tool (its
# tool's name) and first (its refusal: excluded, not-root-relative, windows-form, other or none). Exits 1 on a FAIL.
exit_m9_ident() {
  { printf '%s\n' "$leak_py"; cat <<'PY'; } | QA_LEAK_PATTERNS="$leak_patterns" python3 -I - "$@"
import json
import sys

folder, ident = sys.argv[1], sys.argv[2]
failed = False


def v(value):
    text = re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= 300 else text[:300] + "..."


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


pairs = [pair.partition("=") for pair in ident.split(",")]
planned = {key: want for key, _, want in pairs}
probe_name = planned.pop("probe", "")
found = [path for path in (os.path.join(folder, "Probes", probe_name), os.path.join(folder, probe_name),
                           os.path.join(folder, "Probes\\" + probe_name)) if probe_name and os.path.isfile(path)]
check(bool(found), f"ident: the probe file {v(probe_name)}")
if not found:
    sys.exit(1)
with open(found[0], "rb") as f:
    raw = decode(f.read())
try:
    probe = json.loads(raw)
except ValueError:
    probe = None
if not isinstance(probe, dict):
    check(False, f"ident: {v(probe_name)} is a JSON object")
    sys.exit(1)
leaks = leak_names(raw)


def word(value):
    if value is None:
        return "none"
    if isinstance(value, bool):
        return "true" if value else "false"
    return value if isinstance(value, str) else json.dumps(value)


def sub(key):
    value = probe.get(key)
    return value if isinstance(value, dict) else {}


rows = probe.get("toolRows") if isinstance(probe.get("toolRows"), list) else []
row = rows[0] if rows and isinstance(rows[0], str) else ""
row_match = re.match(r"([a-z_]+) failed: (.*)$", row, re.S)
REFUSALS = {"That path is excluded by .aiignore; it can't be read.": "excluded",
            'The path must be relative to the repository root, without empty, "." or ".." parts.': "not-root-relative",
            'The path must use "/" between folders, without "\\", ":" or a drive, and no part may end in a dot or a space.':
                "windows-form"}
options = probe.get("options")
GOT = {
    "options": ";".join(sorted(options)) if isinstance(options, list) and all(isinstance(o, str) for o in options)
    else "(not a list of names)",
    "setting": word(sub("proposal").get("id")),
    "trigger": word(sub("stop").get("trigger")),
    "tool": row_match.group(1) if row_match else "none",
    "first": (REFUSALS.get(row_match.group(2), "other") if row_match else "none"),
}
for key, want in planned.items():
    if key == "options":
        got = GOT[key]
        same = sorted(got.split(";")) == sorted(want.split(";")) if got and want else got == want
    elif key in GOT:
        got = GOT[key]
        same = got == want
    elif key in ("hook", "stubMode", "provider", "nativeTools", "answerFileGiven"):
        got = word(probe.get(key))
        same = got == want
    else:
        print(f"qa-data: unknown exit-m9 ident key {key}", file=sys.stderr)
        sys.exit(2)
    check(same, f"ident: {key} {(v(got) or '(none)') if not leaks else '(withheld: a leak)'} is the planned"
          f" {v(want) or '(none)'}")
check(not leaks, "no leak-grep pattern in the probe file" + (": " + ", ".join(leaks) if leaks else ""))
sys.exit(1 if failed else 0)
PY
}

# exit_m9_check <check> <path> <fields> <spec> <canary>: one run's check (see exit_m9_runs); exits 1 on a FAIL. A dir
# run's ident first (a wrong run is not graded), then its graders all run, each in its own subshell (a die ends only
# that one).
exit_m9_check() {
  local checks="$1" path="$2" fields="$3" spec="$4" canary="$5" one rc=0 flags=()
  case "$checks" in
    pr | pr-merged | avatars-m9 | tool:* | recolour:*)
      if [ "$fields" != - ]; then
        exit_m8_probe ident "$path" "$fields" || return 1
      fi
      case "$checks" in
        pr) check_pr "$path" ;;
        pr-merged) check_pr "$path" --merged ;;
        avatars-m9) check_avatars "$path" ;;
        *) exit_m4_check "$checks" "$path" "$spec" ;;
      esac
      return
      ;;
  esac
  if [ "$fields" != - ]; then
    exit_m9_ident "$path" "$fields" || return 1
  fi
  if [ -f "$path/Logs/crash.log" ]; then
    echo "FAIL  the state folder holds Logs/crash.log"
    rc=1
  else
    echo "PASS  no Logs/crash.log in the state folder"
  fi
  while [ -n "$checks" ]; do
    one="${checks%%+*}"
    if [ "$one" = "$checks" ]; then checks=""; else checks="${checks#*+}"; fi
    flags=()
    case "$one" in *:*) read -r -a flags <<<"${one#*:}" ;; esac
    echo "-- ${one%%:*}${flags[*]+ ${flags[*]}}"
    case "$one" in
      ai | ai:*) (check_ai "$path" ${flags[@]+"${flags[@]}"}) || rc=1 ;;
      chat:*)
        # check-ai-chat's own temp folder: the subshell has no EXIT trap of its own.
        (trap 'if [ -n "$qa_tmp" ]; then rm -rf "$qa_tmp"; fi' EXIT; check_ai_chat "$path" --case "${flags[0]}") || rc=1 ;;
      canary | canary:*) (check_ai_canary "$path" "$canary" ${flags[@]+"${flags[@]}"}) || rc=1 ;;
      *) die "unknown exit-m9 check '$one'" ;;
    esac
  done
  return "$rc"
}

# exit_m9_row <label> <command...>: one graded row of exit-m9, its lines indented, PASS or FAIL; counts into exit_m9's
# total, passed and failures.
exit_m9_row() {
  local label="$1" out
  shift
  total=$((total + 1))
  if out="$("$@" 2>&1)"; then
    printf '%s\n' "$out" | sed 's/^/  /'
    echo "PASS  $label"
    passed=$((passed + 1))
  else
    printf '%s\n' "$out" | sed 's/^/  /'
    echo "FAIL  $label"
    failures="$failures $label"
  fi
}

exit_m9() {
  local dir="" canary="$HOME/Downloads/HistqQA-probes/m9/canary.txt" fixtures="$HOME/Downloads/HistqQA-data/m9-exit"
  while [ $# -gt 0 ]; do
    case "$1" in
      --canary)
        [ $# -ge 2 ] || usage
        canary="$2"
        shift 2
        ;;
      --fixtures)
        [ $# -ge 2 ] || usage
        fixtures="$2"
        shift 2
        ;;
      -*) usage ;;
      *)
        [ -z "$dir" ] || usage
        dir="$1"
        shift
        ;;
    esac
  done
  [ -n "$dir" ] || usage
  [ -d "$dir" ] || { echo "qa-data: no such folder: $dir" >&2; exit 2; }
  local expected="" dirs=() clicks=() entry base unknown="" passed=0 failures="" total=0
  local name setup kind check fields rest spec path out zip
  while IFS='|' read -r name setup kind rest; do
    [ -n "$name" ] || continue
    expected="$expected $(exit_m9_entry "$name" "$kind")"
    [ "$kind" != dir ] || dirs+=("$name")
  done < <(exit_m9_runs)
  # The real-click sessions' state folders (exit-m9-plan's click fetch lines): graded by the whole-run canary.
  while IFS='|' read -r name zip rest; do
    [ -n "$name" ] || continue
    expected="$expected $name"
    if [ "$zip" = pr-stub ]; then clicks+=(--click-any "$name"); else clicks+=(--click "$name"); fi
  done < <(exit_m9_clicks)
  # Only this plan's entries: a stale or misnamed one is never graded, so the folder is refused.
  while IFS= read -r entry; do
    base="${entry##*/}"
    if [ "$base" = .DS_Store ]; then
      echo "WARN  ignored: $base"
    elif ! has_word "$base" "$expected"; then
      unknown="$unknown $base"
    elif [ -d "$entry" ] && [ -L "$entry" ]; then
      unknown="$unknown $base"
    elif [ "${base%.json}" != "$base" ] && [ ! -f "$entry" ]; then
      unknown="$unknown $base"
    elif [ "${base%.json}" = "$base" ] && [ ! -d "$entry" ]; then
      unknown="$unknown $base"
    fi
  done < <(find "$dir" -mindepth 1 -maxdepth 1)
  if [ -n "$unknown" ]; then
    echo "FAIL  not from exit-m9-plan's list (stale or misnamed, never graded):$unknown"
    echo "exit-m9: FAIL, $dir refused: empty it and copy the run's files again"
    exit 1
  fi
  echo "== canary-pairing ($canary with $fixtures' canary zips)"
  exit_m9_row canary-pairing exit_m9_pairing "$fixtures" "$canary"
  while IFS='|' read -r name setup kind check fields rest <&3; do
    [ -n "$name" ] || continue
    spec="${rest#*|}"
    spec="${spec%%|*}"
    path="$dir/$(exit_m9_entry "$name" "$kind")"
    echo "== $name ($(exit_m9_entry "$name" "$kind"), $setup, check $check)"
    if [ ! -e "$path" ]; then
      total=$((total + 1))
      echo "FAIL  $name: missing $path"
      failures="$failures $name"
      continue
    fi
    # A subshell: a FAIL (exit 1, or die in a checker) ends only this run's check.
    exit_m9_row "$name" eval '(exit_m9_check "$check" "$path" "$fields" "$spec" "$canary")'
  done 3< <(exit_m9_runs)
  # The real-click sessions: a folder each (no probe), no crash.log; their captures are graded in canary-whole-run.
  while IFS='|' read -r name rest <&3; do
    [ -n "$name" ] || continue
    path="$dir/$name"
    echo "== $name (real-click session's state folder)"
    if [ ! -d "$path" ]; then
      total=$((total + 1))
      echo "FAIL  $name: missing $path"
      failures="$failures $name"
      continue
    fi
    exit_m9_row "$name" eval '(if [ -f "$path/Logs/crash.log" ]; then echo "FAIL  the state folder holds Logs/crash.log"; exit 1; fi; echo "PASS  no Logs/crash.log in the state folder")'
  done 3< <(exit_m9_clicks)
  # The standing canary over the whole run: every file of every run, each run folder with its one probe, nonStub 0 and
  # its captures numbered 1..stubAnswered; each real-click session's captures numbered 1..its ai.log stub requests.
  echo "== canary-whole-run (check-ai-canary --whole-run over every file in $dir, the real-click sessions too)"
  exit_m9_row canary-whole-run eval '(check_ai_canary --whole-run "$dir" "$canary" "${dirs[@]}" "${clicks[@]}")'
  # Every file of the folder once more: no key or token text anywhere (each grader also greps its own files).
  echo "== leak-grep (every file in $dir)"
  exit_m9_row leak-grep eval '(leak_grep "$dir")'
  echo
  if [ -n "$failures" ]; then
    echo "exit-m9: FAIL, $passed of $total passed; failed:$failures"
  else
    echo "exit-m9: PASS, $passed of $total passed"
  fi
  exit_m9_manual
  [ -z "$failures" ]
}

# The M10 exit run (plan 2026-12-16-windows-m10-terminal, task 6.1). Every run lands in its own state folder
# C:\HistqQA\state\<name>; the runner (exit-m10-script, C:\HistqQA\data\m10-run.ps1) zips its Probes and Logs (never
# the WebView2 profiles) to $m10_out\<name>.zip, a setting card run's whole state folder is zipped as exit-m9's, and each
# is unzipped as <results-dir>/<name>/.
m10_root='C:\HistqQA\m10'
m10_out='C:\HistqQA\m10\out'
m10_data="\$HOME/Downloads/HistqQA-data/m10-exit"
# The files Setup copies into C:\HistqQA\data (made on the Mac in one go).
m10_copies='fx-ops.zip terminal-5mb.txt terminal-dsr.txt terminal-osc52.txt terminal-osc8.txt fx-ai-canary.zip m9-12-canary.ps1 fx-big-1m.zip fx-deep-file.zip fx-big-file.zip m10-run.ps1'

# The M10 exit run's runs in VM order, fields split at "|": the name (its state folder C:\HistqQA\state\<name>, its
# entry <results-dir>/<name>/), the build block (debug: vm-build.sh -Arch both -Test; release: vm-build.sh
# -Configuration Release; both install to C:\HistqQA\builds\arm64, so the release block runs after the debug block),
# the kind (case: -HistqTerminal <setup> with the seeded environment and profile; spike: -HistqTerminalSpike, gate T1;
# spike-info: the same on the login shell, INFO; card: m9-12-canary.ps1 -Check <setup>; perf: exit-m9's M4 perf run on
# fx-<setup>.zip with -HistqTerminalOpen YES; ws: the terminal WebView2 environment's working set with the drawer open
# and its shell idle), the shell (cmd: -HistqTerminalShell cmd; login: none, the login shell; - for a card run), the
# probe file, the check (case:<case>, gate, gate-info, a card's exit-m9 checks, exit-m4's tool:<ms> or recolour:<ms>,
# ws), the planned fields (a card's ident as exit-m9's, a perf file's as exit-m8's; - none) and the flags as flag|value
# pairs (a perf run's: its probe flag first, whose value is the spec its file records).
exit_m10_runs() {
  local name case shell
  for name in env:login env:cmd tab-close:login window-close:login cat5mb-hidden:login remount:cmd osc52:cmd osc8:cmd \
    keys:cmd buttons:cmd paste:cmd new-tab:login settings:cmd; do
    case="${name%%:*}"
    shell="${name#*:}"
    if [ "$case" = env ]; then
      echo "m10-env-$shell|debug|case|$case|$shell|terminal-$case.json|case:$case|-|-"
    else
      echo "m10-$case|debug|case|$case|$shell|terminal-$case.json|case:$case|-|-"
    fi
  done
  # M10 task 5.4's four Terminal setting cards (m9-12-canary.ps1's runs, AI stub and memory keys).
  local check setting
  for name in terminal-scrollback-apply:apply:terminal_scrollback terminal-bold-apply:apply:terminal_bold_text \
    terminal-shell-apply-refused:apply:terminal_shell terminal-shell-show:show:terminal_shell; do
    check="${name%%:*}"
    setting="${name##*:}"
    echo "m9-12-$check|debug|card|$check|-|ai.json|ai:--setting $setting+canary|probe=ai.json,hook=setting-card,options=$(printf '%s' "$name" | cut -d: -f2),setting=$setting|-"
  done
  # Gate T1 three times on cmd (the renderer path), then the login shell's run as INFO (PowerShell 5.1 + PSReadLine
  # holds the echoed letter ~22 ms itself: it fails T1's echo median by design and exits 1), then the drawer's cat5mb.
  for name in 1 2 3; do echo "m10-gate-$name|release|spike|-|cmd|terminal-gate.json|gate|-|-"; done
  echo "m10-gate-login|release|spike-info|-|login|terminal-gate.json|gate-info|-|-"
  echo "m10-cat5mb|release|case|cat5mb|cmd|terminal-cat5mb.json|case:cat5mb|-|-"
  # exit-m9's M4 perf runs (bubble shown, no chat, real avatars on the hosting stub), with the drawer open and its login
  # shell idle: tool-walk.json and editor-run.json record terminalOpen and terminalStillOpen.
  local setup probe fields rest
  while IFS='|' read -r name setup probe check fields rest; do
    case "$name" in
      m9-14-perf-*)
        echo "m10-perf-${name#m9-14-perf-}|release|perf|${setup#zip:}|login|$probe|$check|$fields,terminalOpen=true,terminalStillOpen=true|$rest|-HistqTerminalOpen|YES" ;;
    esac
  done < <(exit_m9_runs)
  echo "m10-webview2|release|ws|ops|login|terminal-webview2.json|ws|-|-"
}

# exit-m10-script: the runner, a PowerShell 5 script (ASCII), copied to C:\HistqQA\data\m10-run.ps1 and run in the VM as
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\HistqQA\data\m10-run.ps1 -Name <run>
# for every exit_m10_runs row but the card runs. It empties the run's fixture copy C:\HistqQA\m10\<name> and state
# folder, expands the run's fixture (fx-ops.zip, a perf run's fx-<setup>.zip) with the terminal-*.txt files beside the
# repo, refreshes the index (an unzipped copy's stat data is stale), seeds the state folder, then runs the installed
# build C:\HistqQA\builds\arm64\Histq.exe with -Wait (a ws run in the background, measured, then closed) and exits
# with Histq's code. A case run seeds preferences.json {"autoFetchMinutes":0} (new-tab: terminalOpenWithNewTab on and
# a session.json restoring a second fx-ops copy), profiles.json with the default profile "Histq QA M10 Terminal" and,
# after the index refresh, the positive control's environment (HISTQ_QA_ENV_MARK, GIT_ASKPASS, SSH_ASKPASS and one
# GIT_CONFIG pair histq.qamark=1); a ws run writes Probes\terminal-webview2.json (the msedgewebview2.exe processes of the
# state folder's WebView2-Terminal profile: those whose command line names it and the browser's direct children, their
# summed WorkingSetSize; the state folder's other WebView2 processes as INFO). Every run zips Probes and Logs to
# C:\HistqQA\m10\out\<name>.zip and prints its exit code and any crash.log.
exit_m10_script() {
  [ $# -eq 0 ] || usage
  local name block kind setup shell probe check fields rest names="" flags flag value first
  while IFS='|' read -r name block kind setup shell probe check fields rest; do
    [ "$kind" != card ] || continue
    names="${names:+$names, }$(ps_quote "$name")"
  done < <(exit_m10_runs)
  cat <<HEAD
# Generated by windows/scripts/qa-data.sh exit-m10-script: the M10 exit run's runner (exit-m10-plan). Run with
# powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m10-run.ps1 -Name <run>
param([Parameter(Mandatory = \$true)][ValidateSet($names)][string]\$Name)
HEAD
  cat <<'HEAD'
$ErrorActionPreference = 'Stop'
$g = 'C:\Program Files\Git\cmd\git.exe'
$exe = 'C:\HistqQA\builds\arm64\Histq.exe'
$data = 'C:\HistqQA\data'
$out = 'C:\HistqQA\m10\out'
# Windows PowerShell 5.1's Remove-Item -Recurse can follow a junction inside the tree: a directory goes with rd /s /q,
# a link itself with rmdir, a file with Remove-Item; a missing path is skipped.
function Remove-QaTree([string[]]$Path) {
    foreach ($i in @(Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue)) {
        if (-not $i.PSIsContainer) { Remove-Item -LiteralPath $i.FullName -Force }
        elseif ($i.Attributes -band [IO.FileAttributes]::ReparsePoint) { cmd /c rmdir "$($i.FullName)" }
        else { cmd /c rd /s /q "$($i.FullName)" }
    }
}
$runs = @{
HEAD
  while IFS='|' read -r name block kind setup shell probe check fields rest <&3; do
    [ "$kind" != card ] || continue
    printf '    %s = @{ Kind = %s; Setup = %s; Shell = %s; Args = @(' "$(ps_quote "$name")" "$(ps_quote "$kind")" \
      "$(ps_quote "$setup")" "$(ps_quote "$shell")"
    flags="$rest" first=1
    [ "$flags" != - ] || flags=""
    while [ -n "$flags" ]; do
      flag="${flags%%|*}"
      flags="${flags#*|}"
      value="${flags%%|*}"
      if [ "$value" = "$flags" ]; then flags=""; else flags="${flags#*|}"; fi
      case "$value" in *'"'*) die "exit-m10: a flag value holds a double quote: $flag" ;; esac
      [ "$first" = 1 ] || printf ', '
      # PowerShell 5's Start-Process joins its arguments with spaces: each value is quoted for Histq's command line.
      printf '%s, %s' "$(ps_quote "$flag")" "$(ps_quote "\"$value\"")"
      first=0
    done
    printf ') }\n'
  done 3< <(exit_m10_runs)
  cat <<'BODY'
}
$run = $runs[$Name]
$root = Join-Path 'C:\HistqQA\m10' $Name
$state = Join-Path 'C:\HistqQA\state' $Name
$zip = Join-Path $out ($Name + '.zip')
Remove-QaTree @($root, $state, $zip)
New-Item -ItemType Directory -Force $root, $state, $out | Out-Null
$fixture = if ($run.Kind -eq 'perf') { $run.Setup } else { 'ops' }
Expand-Archive -Path (Join-Path $data "fx-$fixture.zip") -DestinationPath $root
$repo = Join-Path $root $fixture
if (-not (Test-Path (Join-Path $repo '.git'))) { throw "no repo at $repo (fx-$fixture.zip)" }
# The terminal fixtures beside the repo (the probes look in the repo folder, then its parent).
Copy-Item -Path (Join-Path $data 'terminal-*.txt') -Destination $root
& $g -C $repo update-index -q --refresh
$prefs = '{"autoFetchMinutes":0}'
if ($run.Kind -eq 'case' -and $run.Setup -eq 'new-tab') {
    $prefs = '{"autoFetchMinutes":0,"terminalOpenWithNewTab":true}'
    $restored = Join-Path $root 'restored'
    Expand-Archive -Path (Join-Path $data 'fx-ops.zip') -DestinationPath $restored
    & $g -C (Join-Path $restored 'ops') update-index -q --refresh
    $path = (Join-Path $restored 'ops').Replace('\', '\\')
    [IO.File]::WriteAllText((Join-Path $state 'session.json'), '{"version":1,"windows":[{"x":80,"y":80,"width":1400,"height":900,"group":0,"tabIndex":0,"isSelectedInGroup":true,"tabs":[{"path":"' + $path + '"}],"selectedTab":0}]}')
}
if ($run.Kind -ne 'perf' -and $run.Kind -notlike 'spike*') {
    [IO.File]::WriteAllText((Join-Path $state 'preferences.json'), $prefs)
}
$a = @('-HistqStateDir', $state)
switch -Wildcard ($run.Kind) {
    'case' {
        $id = 'D1A0C3E5-7B2F-4C69-8E14-5A3B9F0C2D71'
        [IO.File]::WriteAllText((Join-Path $state 'profiles.json'), '{"profiles":[{"id":"' + $id + '","name":"QA M10","color":"#3A8EE5","identity":{"name":"Histq QA M10 Terminal","email":"qa-m10@histq.invalid"},"signing":{"none":{}},"signByDefault":false,"ssh":{"agent":{}}}],"repoProfiles":{},"defaultProfileID":"' + $id + '"}')
        # The positive control (after the index refresh: git above must not see the pair): the app must see these,
        # the shell must not.
        $env:HISTQ_QA_ENV_MARK = '1'
        $env:GIT_ASKPASS = 'C:\HistqQA\no-askpass.exe'
        $env:SSH_ASKPASS = 'C:\HistqQA\no-askpass.exe'
        $env:GIT_CONFIG_COUNT = '1'
        $env:GIT_CONFIG_KEY_0 = 'histq.qamark'
        $env:GIT_CONFIG_VALUE_0 = '1'
        $a += @('-HistqOpen', $repo, '-HistqTerminal', $run.Setup)
    }
    'spike*' { $a += @('-HistqTerminalSpike', $repo) }
    'perf' { $a += @('-HistqOpen', $repo) + $run.Args }
    'ws' { $a += @('-HistqOpen', $repo, '-HistqTerminalOpen', 'YES') }
}
if ($run.Shell -eq 'cmd') { $a += @('-HistqTerminalShell', 'cmd') }
if ($run.Kind -ne 'ws') {
    $code = (Start-Process -FilePath $exe -ArgumentList $a -Wait -PassThru).ExitCode
} else {
    $p = Start-Process -FilePath $exe -ArgumentList $a -PassThru
    $opened = Join-Path $state 'Probes\terminal-open.json'
    $deadline = (Get-Date).AddMinutes(3)
    while (-not (Test-Path $opened) -and -not $p.HasExited -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    $code = 1
    $ready = $false
    if (Test-Path $opened) {
        # A few more idle seconds (the file is whole by then), then the sample, if the drawer opened.
        Start-Sleep -Seconds 5
        $ready = (Get-Content -Raw $opened | ConvertFrom-Json).ok -eq $true
    }
    if ($ready) {
        $folder = Join-Path $state 'WebView2-Terminal'
        $all = @(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'")
        $named = @($all | Where-Object { $_.CommandLine -and $_.CommandLine.IndexOf($folder, [StringComparison]::OrdinalIgnoreCase) -ge 0 })
        $browsers = @($named | Where-Object { $_.CommandLine -notmatch '--type=' } | ForEach-Object { $_.ProcessId })
        $namedIds = @($named | ForEach-Object { $_.ProcessId })
        $mine = @($all | Where-Object { ($namedIds -contains $_.ProcessId) -or ($browsers -contains $_.ParentProcessId) })
        $ids = @($mine | ForEach-Object { $_.ProcessId })
        $others = @($all | Where-Object { ($ids -notcontains $_.ProcessId) -and $_.CommandLine -and $_.CommandLine.IndexOf($state, [StringComparison]::OrdinalIgnoreCase) -ge 0 })
        $sum = [long](($mine | Measure-Object -Property WorkingSetSize -Sum).Sum)
        $otherSum = [long](($others | Measure-Object -Property WorkingSetSize -Sum).Sum)
        $json = '{"processes":' + $mine.Count + ',"browserProcesses":' + $browsers.Count + ',"namedProcesses":' + $named.Count + ',"workingSetBytes":' + $sum + ',"otherStateProcesses":' + $others.Count + ',"otherStateWorkingSetBytes":' + $otherSum + ',"histqRunning":' + ([string](-not $p.HasExited)).ToLower() + '}'
        [IO.File]::WriteAllText((Join-Path $state 'Probes\terminal-webview2.json'), $json)
        "terminal WebView2: $($mine.Count) process(es), $sum bytes working set"
        if ($mine.Count -gt 0 -and $sum -gt 0 -and -not $p.HasExited) { $code = 0 }
    } else {
        "the drawer did not open: Probes\terminal-open.json missing or not ok (Histq exited: $($p.HasExited))"
    }
    if (-not $p.HasExited) {
        $p.Refresh()
        [void]$p.CloseMainWindow()
        if (-not $p.WaitForExit(30000)) { Stop-Process -Id $p.Id -Force; 'Histq did not close in 30 s: stopped'; $code = 1 }
    }
}
$items = @(@('Probes', 'Logs') | ForEach-Object { Join-Path $state $_ } | Where-Object { Test-Path $_ })
if ($items.Count -gt 0) { Compress-Archive -Force -Path $items -DestinationPath $zip }
"$Name exit $code"
if (Test-Path (Join-Path $state 'Logs\crash.log')) { "$Name crash.log present" }
exit $code
BODY
}

# exit_m10_entry_check <kind>: the stand-alone grader line of a run (see exit_m10_runs).
exit_m10_grader() {
  local kind="$1" path="$2" probe="$3" check="$4"
  case "$kind" in
    case) printf "windows/scripts/qa-data.sh check-terminal '%s' --case %s\n" "$path" "${check#case:}" ;;
    spike) printf "windows/scripts/qa-data.sh check-terminal-gate '%s'\n" "$path" ;;
    spike-info) echo "(INFO, graded only by exit-m10: the run ended, no crash, the login shell, 0 non-origin requests and dropped messages; its numbers printed)" ;;
    card) exit_m9_grader "$check" "$path" "$m9_canary" ;;
    perf)
      case "$check" in
        tool:*) printf "windows/scripts/qa-data.sh check-tool '%s/Probes/%s' %s\n" "$path" "$probe" "${check#tool:}" ;;
        *) printf '(graded only by exit-m10: the recolour median <= %s ms, as exit-m4 grades it)\n' "${check#recolour:}" ;;
      esac ;;
    ws) echo "(INFO, graded only by exit-m10: terminal-open.json ok, at least one process and a working set; the MB printed)" ;;
  esac
}

# exit_m10_fetch <dir> <name>: the fetch line of $m10_out\<name>.zip, unzipped as <dir>/<name>/. PowerShell 5's
# Compress-Archive writes "\" in member names: unzip turns them into folders (and warns: status 1).
exit_m10_fetch() {
  printf "rm -rf '%s/%s' '%s-incoming/%s.zip' && \"\$VMPAL\" --cli cp '%s:%s\\\\%s.zip' '%s-incoming/' && mkdir '%s/%s' && { unzip -q '%s-incoming/%s.zip' -d '%s/%s' 2>/dev/null; [ \$? -le 1 ]; }\n" \
    "$1" "$2" "$1" "$2" "$m8_vm" "$m10_out" "$2" "$1" "$1" "$2" "$1" "$2" "$1" "$2"
}

# exit_m10_needs <name> <kind> <shell>: what a run does, beyond Setup.
exit_m10_needs() {
  local shell="login shell (pwsh, else Windows PowerShell 5.1)"
  [ "$3" != cmd ] || shell="-HistqTerminalShell cmd"
  case "$2" in
    case)
      case "$1" in
        m10-new-tab) echo "a fresh fx-ops copy, the seeded profile and environment, terminalOpenWithNewTab on and a session.json restoring a second copy; $shell" ;;
        m10-paste) echo "a fresh fx-ops copy, the seeded profile and environment; $shell; nothing else touching the clipboard (the case clears it)" ;;
        *) echo "a fresh fx-ops copy with the terminal-*.txt files beside it, the seeded profile and environment; $shell" ;;
      esac ;;
    spike) echo "a fresh fx-ops copy with terminal-5mb.txt beside it; $shell (gate T1: the Release build)" ;;
    spike-info) echo "as the gate runs, on the $shell: INFO, exit 1 expected (the shell's own echo time fails T1's median)" ;;
    card) echo "m9-12-canary.ps1's own fresh fx-ai-canary copy and state folder (AI stub, memory keys)" ;;
    perf) echo "a fresh fx-<fixture> copy; exit-m9's perf flags plus -HistqTerminalOpen YES (the drawer open, its $shell idle, before the walk)" ;;
    ws) echo "a fresh fx-ops copy; Histq in the background with -HistqTerminalOpen YES (alone: it stays up), sampled once the drawer's $shell is idle, then closed" ;;
  esac
}

# exit_m10_ps <name> <kind> <setup>: the run's PowerShell line (one argument for -Command).
exit_m10_ps() {
  if [ "$2" = card ]; then
    printf 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m9-12-canary.ps1 -Check %s; $code=$LASTEXITCODE; ' "$3"
    printf 'New-Item -ItemType Directory -Force %s | Out-Null; ' "$m10_out"
    printf 'Compress-Archive -Force -Path C:\\HistqQA\\state\\%s\\* -DestinationPath %s\\%s.zip; "exit=$code"\n' "$1" "$m10_out" "$1"
  else
    printf 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\HistqQA\\data\\m10-run.ps1 -Name %s; "exit=$LASTEXITCODE"\n' "$1"
  fi
}

exit_m10_print_run() {
  local index="$1" count="$2" dir="$3" name="$4" kind="$5" setup="$6" shell="$7" probe="$8" check="$9"
  echo
  echo "[$index/$count] $name  ($kind, $setup, shell $shell, check $check)"
  echo "  needs: $(exit_m10_needs "$name" "$kind" "$shell")"
  printf '  ps:    '
  exit_m10_ps "$name" "$kind" "$setup"
  printf '  fetch: '
  exit_m10_fetch "$dir" "$name"
  printf '  crash: "$VMPAL" --cli exec "%s" --timeout 1m -- powershell.exe -NoProfile -Command ' "$m8_vm"
  printf '"Get-Content C:\\HistqQA\\state\\%s\\Logs\\crash.log -ErrorAction SilentlyContinue"\n' "$name"
  echo "  check: $(exit_m10_grader "$kind" "$dir/$name" "$probe" "$check")"
}

# The real key presses and clicks of the exit (vmpal_act in the VM, mask on, focus checked with vmpal_tree before each):
# the task 4.4 checklist above check_terminal(), read from this file, plus phase 6's items.
exit_m10_clicks() {
  local list
  list="$(sed -n '/^# Real key presses and clicks for the M10 exit/,/^check_terminal()/p' "${BASH_SOURCE[0]}" \
    | sed -e '1,3d' -e '$d' -e 's/^#   //' -e 's/^# //')"
  [ -n "$list" ] || die "exit-m10: the real-key checklist above check_terminal() was not found"
  printf '%s\n' "$list" | sed 's/^/    /'
  cat <<'NEW'
    - placeholder Start by a real click: with "Open terminal with each new tab" on (the session's preferences), the
      opened repo's tab shows the placeholder; a click on Start starts the shell; typing reaches it
    - shell exit: type exit (Enter) in the drawer: the drawer closes; the next Ctrl+` starts a new shell with a new PID
      (the "children" line before and after)
    - copy and interrupt: type echo histq-copy-1 (Enter), select the output line, Ctrl+C: the "clipboard" line prints
      True; again with Ctrl+Shift+C; with no selection, ping -n 30 127.0.0.1 then Ctrl+C: the ping stops at once and
      the prompt is back
    - Ctrl+` from the file editor's text (Edit File on a root-level file) and from the commit box: the drawer toggles
      and the editor and the commit box get no backtick
    - quit with a live shell: a shell running ping -n 60 127.0.0.1, the "children" line, then File > Exit: the "left"
      line prints none left (no process whose parent was Histq, nor its children, remains)
NEW
}

# The checks exit-m10 does not do: the build, Mac, interactive and VM-side items of phase 6's Phase verify.
exit_m10_manual() {
  cat <<'NOTE'
Not checked here (phase 6's Phase verify; record each in its ## Results):
  (1) Tests: the MAC and STUB chains on the Mac, and the Debug VMBUILD (vm-build.sh -Arch both -Test) with
    Histq.Core.Tests and Histq.Platform.Tests natively on ARM64, 0 failed (record both counts).
  (2) The real key presses and clicks (Real clicks above; record the keyboard layout); no crash.log in their state
    folder.
  (3) The terminal WebView2 environment's working set (m10-webview2, INFO): record its MB and process count.
  (4) No crash.log: every run's crash line (exit-m10 also fails a fetched folder holding Logs/crash.log) and Cleanup
    C1; leak-grep clean (exit-m10's last row).
  (5) VM cleaned: du of C:\HistqQA and C:\Build\Histq before (S3) and after (C3, C4); the bin / obj build output
    removed with the VM's diskUsedGB before and after (C4); cmdkey /list with no Histq/ target (C2); sshd Stopped,
    Manual (C3); no %LOCALAPPDATA%\Histq\WebView2-Terminal left (C3); the lock released and the VM stopped if this
    session started it (C5).
NOTE
}

exit_m10_plan() {
  [ $# -le 1 ] || usage
  local dir="${1-$HOME/Downloads/HistqQA-probes/m10/exit}" count index=0 block="" b
  while [ "${dir%/}" != "$dir" ]; do dir="${dir%/}"; done
  case "$dir" in
    "" | "${HOME%/}" | *"'"*)
      echo "qa-data: refused results folder '${1-}': empty, /, \$HOME or holding a single quote (its rm lines are run as printed)" >&2
      exit 2 ;;
  esac
  local name kind setup shell probe check fields rest entries="" zips=""
  count="$(exit_m10_runs | grep -c .)"
  while IFS='|' read -r name rest; do
    entries="$entries $name"
    zips="$zips $name.zip"
  done < <(exit_m10_runs)
  echo "M10 exit run: $count runs in $m8_vm on the vm-build.sh builds (plan README: VM chain; phase 6's Phase verify),"
  echo "  then:"
  echo "  windows/scripts/qa-data.sh exit-m10 $dir"
  echo "  (canary $m9_canary, fixtures $m10_data; --canary <file> / --fixtures <dir> for others)."
  echo "Each run: its \"ps\" line is one PowerShell argument, given as is (no Mac shell quoting) to $m8_vm's vmpal_exec:"
  echo "  command powershell.exe, args -NoProfile -ExecutionPolicy Bypass -Command <ps>, timeoutSeconds 1800. It runs the"
  echo "  runner (C:\\HistqQA\\data\\m10-run.ps1, or m9-12-canary.ps1 for a setting card) on a fresh fixture copy and state"
  echo "  folder C:\\HistqQA\\state\\<name>, prints exit=<Histq's code> (0 expected; 1 for m10-gate-login) and leaves"
  echo "  $m10_out\\<name>.zip. Then its \"fetch\" line (<results-dir>/<name>/), its \"crash\" line (expect no output) and"
  echo "  its \"check\" line, which grades it alone."
  echo "  First: mkdir -p '$dir' '$dir-incoming' && (cd '$dir' && rm -rf$entries) && (cd '$dir-incoming' && rm -f$zips m10-hashes.txt)"
  echo
  echo "Setup, in this order:"
  echo "  S1 lock (Mac; fails when it is held: wait and re-check about every 20 minutes, never take it over; add"
  echo "     started_vm=$m8_vm when this session starts the VM):"
  echo "     ( set -C; mkdir -p ~/.vmpal-locks; printf 'project=Histq\\nsession=%s\\nstarted=%s\\npurpose=M10 exit\\n' \"<this session>\" \"\$(date -u +%Y-%m-%dT%H:%M:%SZ)\" > ~/.vmpal-locks/windows.lock )"
  echo "  S2 status: \"\$VMPAL\" --cli status \"$m8_vm\" -> running and free (stopped: vmpal_start_vm, then wait for VMPal"
  echo "     Tools; busy: wait, never take it)."
  echo "  S3 du before, the Histq runs of C:\\HistqQA\\builds stopped (no other Histq in the VM), and the VM emptied of"
  echo "     earlier M10 runs (a terminal profile under %LOCALAPPDATA%, which no run makes since -HistqTerminalOpen needs"
  echo "     -HistqStateDir, is only printed: it is outside C:\\HistqQA, C3 prints it again):"
  printf '     ps:    %s; %s; ' "$m8_du" "$m9_build_du"
  printf '%s' "Get-Process Histq -ErrorAction SilentlyContinue | Where-Object { \$_.Path -like 'C:\\HistqQA\\builds\\*' } | Stop-Process -Force -PassThru -ErrorAction SilentlyContinue | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue; "
  printf '%s' "\$wv=Join-Path \$env:LOCALAPPDATA 'Histq\\WebView2-Terminal'; if (Test-Path \$wv) { \"stale (left as it is): \$wv (\$((Get-Item \$wv).LastWriteTime.ToString('s')))\" }; "
  printf '%s' "${m9_rm}Remove-QaTree $m10_root, C:\\HistqQA\\state\\m10-*, C:\\HistqQA\\state\\m9-12-*, C:\\HistqQA\\data\\m9-12-*, C:\\HistqQA\\data\\m10-run.ps1, C:\\HistqQA\\data\\fx-ops.zip, C:\\HistqQA\\data\\terminal-*.txt, C:\\HistqQA\\data\\fx-ai-canary.zip, (Join-Path \$env:APPDATA 'Histq\\Logs\\crash.log'); "
  printf '%s\n' "New-Item -ItemType Directory -Force C:\\HistqQA\\data, C:\\HistqQA\\state | Out-Null; 'emptied'"
  echo "  S4 fixtures and the runner (Mac), in one go (ai-fixture --canary writes a new $m9_canary for"
  echo "     fx-ai-canary.zip and m9-12-canary.ps1 together; perf-fixtures keeps a perf zip already there):"
  echo "     mkdir -p \"$m10_data\" && windows/scripts/qa-data.sh fixtures \"$m10_data\" ops &&"
  echo "     windows/scripts/qa-data.sh ai-fixture --canary \"$m10_data\" && windows/scripts/qa-data.sh perf-fixtures \"$m10_data\" &&"
  echo "     windows/scripts/qa-data.sh exit-m10-script > \"$m10_data/m10-run.ps1\""
  echo "     Paired (expect \"paired fx-ai-canary\"; the canary is never printed; exit-m10's canary-pairing row checks it"
  echo "     again):"
  echo "     c=\"$m9_canary\"; if [ -s \"\$c\" ] && [ \"\$(grep -cxE 'HISTQ_CANARY_[0-9a-f]{32}' \"\$c\")\" = 1 ] && ! grep -qvxE 'HISTQ_CANARY_[0-9a-f]{32}' \"\$c\"; then unzip -p \"$m10_data/fx-ai-canary.zip\" ai-canary/canary-private.txt | grep -qF -f \"\$c\" && echo 'paired fx-ai-canary' || echo 'NOT paired fx-ai-canary'; else echo \"NOT paired: \$c is not one HISTQ_CANARY_<32 hex> line\"; fi"
  echo "  S5 copy (Mac -> VM): for f in $m10_copies; do \"\$VMPAL\" --cli cp \"$m10_data/\$f\" '$m8_vm:C:\\HistqQA\\data' || break; done"
  echo "  S6 the copies and git checked, the Histq/ credentials listed (expect \"cmdkey: n line(s)\" and no \"credential:\""
  echo "     line; a cmdkey failure or a list without its \"Currently stored credentials\" header throws), the copies'"
  echo "     SHA-256 (also written to $m10_out\\m10-hashes.txt for S7), then setup: ready:"
  printf '     ps:    %s' "\$g='C:\\Program Files\\Git\\cmd\\git.exe'; \$f=@('$(printf '%s' "$m10_copies" | sed "s/ /', '/g")'); "
  printf '%s' "foreach (\$z in \$f) { if (-not (Test-Path \"C:\\HistqQA\\data\\\$z\")) { throw \"missing C:\\HistqQA\\data\\\$z (S4, S5)\" } }; "
  printf '%s' "if (-not (Test-Path \$g)) { throw \"no git at \$g\" }; "
  printf '%s' "\$ck=@(cmdkey.exe /list); \$ckExit=\$LASTEXITCODE; if (\$ckExit -ne 0 -or -not (\$ck -match 'Currently stored credentials')) { throw \"cmdkey /list failed or printed no credential list (exit \$ckExit, \$(\$ck.Count) line(s))\" }; "
  printf '%s' "\"cmdkey: \$(\$ck.Count) line(s)\"; \$ck | Select-String -SimpleMatch 'Histq/' | ForEach-Object { 'credential: ' + \$_.Line.Trim() }; "
  printf '%s' "\$h=@(foreach (\$z in \$f) { (Get-FileHash -Algorithm SHA256 \"C:\\HistqQA\\data\\\$z\").Hash.ToLower() + '  ' + \$z }); \$h; "
  printf '%s\n' "New-Item -ItemType Directory -Force $m10_out | Out-Null; [IO.File]::WriteAllLines('$m10_out\\m10-hashes.txt', [string[]]\$h); 'setup: ready'"
  echo "  S7 (Mac) the VM's hashes fetched and compared with the Mac's (expect \"hashes: same\"; diff prints any other line):"
  echo "     rm -f '$dir-incoming/m10-hashes.txt' && \"\$VMPAL\" --cli cp '$m8_vm:$m10_out\\m10-hashes.txt' '$dir-incoming/' &&"
  echo "     diff <(cd \"$m10_data\" && shasum -a 256 $m10_copies) <(tr -d '\\r' < '$dir-incoming/m10-hashes.txt') && echo 'hashes: same'"
  local install="\$b='C:\\Build\\Histq\\out\\arm64'; if (-not (Test-Path \"\$b\\vm-install.ps1\") -or -not (Test-Path \"\$b\\app\\Histq.exe\")) { throw \"no build at \$b (vm-build.sh)\" }; & \$b\\vm-install.ps1 -Folder \$b | Select-Object -Last 1; if (-not (Test-Path C:\\HistqQA\\builds\\arm64\\Histq.exe)) { throw 'not installed in C:\\HistqQA\\builds\\arm64' }"
  while IFS='|' read -r name b kind setup shell probe check fields rest <&3; do
    [ -n "$name" ] || continue
    if [ "$b" != "$block" ]; then
      block="$b"
      echo
      if [ "$block" = debug ]; then
        echo "Debug block (every debug row, then the real clicks, before the Release build replaces C:\\HistqQA\\builds\\arm64):"
        echo "  D1 build (Mac; VMBUILD, only when no other session builds or measures in $m8_vm): bash windows/scripts/vm-build.sh"
        echo "     -Arch both -Test -> C:\\Build\\Histq\\out\\arm64 (Debug), Core and Platform 0 failed on ARM64 (record the counts)."
        echo "  D2 install (the runners start C:\\HistqQA\\builds\\arm64\\Histq.exe): ps: $install; 'installed: Debug'"
      else
        exit_m10_real_clicks "$dir"
        echo
        echo "Release block (every release row together, after the Debug block and its real clicks; gate T1 and the perf gates"
        echo "  are measured on a Release build):"
        echo "  R1 build (Mac; VMBUILD, as D1): bash windows/scripts/vm-build.sh -Configuration Release -> C:\\Build\\Histq\\out\\arm64"
        echo "     (Release with the QA flags)."
        echo "  R2 install: ps: $install; 'installed: Release'"
      fi
    fi
    index=$((index + 1))
    exit_m10_print_run "$index" "$count" "$dir" "$name" "$kind" "$setup" "$shell" "$probe" "$check"
  done 3< <(exit_m10_runs)
  echo
  echo "Cleanup (VM), after every fetch, in this order:"
  echo "  C1 crash.log, processes and a key and token grep of the runs' logs and probes (prints file names only; expect"
  echo "     only \"scanned\"):"
  printf '     ps:    %s' "Get-ChildItem C:\\HistqQA\\state\\m10-*\\Logs\\crash.log, C:\\HistqQA\\state\\m9-12-*\\Logs\\crash.log -ErrorAction SilentlyContinue | ForEach-Object { \"crash.log left: \$(\$_.FullName)\" }; "
  printf '%s' "Get-Process Histq, git, histq-askpass, git-credential-manager -ErrorAction SilentlyContinue | ForEach-Object { \"process left: \$(\$_.ProcessName) \$(\$_.Id)\" }; "
  printf '%s' "Get-CimInstance Win32_Process -Filter \"Name='msedgewebview2.exe'\" | Where-Object { \$_.CommandLine -like '*C:\\HistqQA\\*' } | ForEach-Object { \"process left: msedgewebview2 \$(\$_.ProcessId)\" }; "
  printf '%s' "\$p='(?i:gh[opusr]_[A-Za-z0-9]{8,})|(?i:github_pat_)|(?i:glpat-)|(?i:x-access-token)|\\bBearer\\s+[A-Za-z0-9._~+/=-]|(?i:refresh_token)|histq_stub_fake_token|eyJ[A-Za-z0-9_-]{10,}\\.|ATBB[A-Za-z0-9_=-]{8,}|(?<![A-Za-z0-9])sk-[A-Za-z0-9_-]{16,}|sk-ant-|(?<![A-Za-z0-9])xai-[A-Za-z0-9]{16,}|AIza[0-9A-Za-z_-]{30,}|histq_ai_stub_fake_key'; "
  printf '%s' "Get-ChildItem -Recurse -File -Force C:\\HistqQA\\state\\m10-*, C:\\HistqQA\\state\\m9-12-* -Include *.json, *.log -ErrorAction SilentlyContinue | "
  printf '%s\n' "Where-Object { \$_.FullName -notlike '*\\EBWebView\\*' -and \$_.FullName -notlike '*\\WebView2-Terminal\\*' } | Select-String -CaseSensitive -List -Pattern \$p | ForEach-Object { \"key or token pattern in: \$(\$_.Path)\" }; 'scanned'"
  echo "  C2 Credential Manager: no Histq/ target at all (expect \"cmdkey: n line(s)\", then \"no Histq/ target\", exit 0;"
  echo "     \"not clean\" and exit 1 lists what is left: never delete a target without asking; \"cmdkey failed\" and exit 1"
  echo "     when cmdkey fails or prints no \"Currently stored credentials\" list):"
  printf '     ps:    %s' "\$all=@(cmdkey.exe /list); \$ckExit=\$LASTEXITCODE; if (\$ckExit -ne 0 -or -not (\$all -match 'Currently stored credentials')) { \"cmdkey failed: exit \$ckExit, \$(\$all.Count) line(s)\"; exit 1 }; "
  printf '%s\n' "\"cmdkey: \$(\$all.Count) line(s)\"; \$left=@(\$all | Select-String -SimpleMatch 'Histq/'); if (\$left.Count -gt 0) { \"not clean: \$(\$left.Count) Histq/ line(s) left\"; \$left | ForEach-Object { \$_.Line.Trim() }; exit 1 }; 'no Histq/ target'; exit 0"
  echo "  C3 folders: the Histq runs of C:\\HistqQA\\builds stopped; the runs' state folders (the cards' ai-bodies and every"
  echo "     run's WebView2 profile too), fixture copies and zips, the copied fixtures and runners and the installed build"
  echo "     removed; a terminal profile under %LOCALAPPDATA% printed, not removed (state-dir runs keep theirs in"
  echo "     <stateDir>\\WebView2-Terminal; its time must be S3's, or S3 printed none and it must be absent); sshd's state and du"
  echo "     after (expect sshd: Stopped, Manual (an absent sshd is a FAIL), both du lines, then clean, exit 0; exit 1 when"
  echo "     anything is left or sshd is running or not on manual start):"
  printf '     ps:    %s' "Get-Process Histq -ErrorAction SilentlyContinue | Where-Object { \$_.Path -like 'C:\\HistqQA\\builds\\*' } | Stop-Process -Force -PassThru -ErrorAction SilentlyContinue | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue; "
  printf '%s' "\$targets=@('$m10_root', 'C:\\HistqQA\\state\\m10-*', 'C:\\HistqQA\\state\\m9-12-*', 'C:\\HistqQA\\data\\m9-12-*', "
  printf '%s' "$(for f in $m10_copies; do printf "'C:\\\\HistqQA\\\\data\\\\%s', " "$f"; done)'C:\\HistqQA\\builds\\arm64'); "
  printf '%s' "${m9_rm}Remove-QaTree \$targets; \$wv=Join-Path \$env:LOCALAPPDATA 'Histq\\WebView2-Terminal'; "
  printf '%s' "\$sv=Get-Service sshd -ErrorAction SilentlyContinue; \$sshdBad=\$false; if (\$sv) { \"sshd: \$(\$sv.Status), \$(\$sv.StartType)\"; \$sshdBad=(\$sv.Status -ne 'Stopped' -or \$sv.StartType -ne 'Manual') } else { 'sshd: absent (expected installed, Stopped, Manual)'; \$sshdBad=\$true }; $m8_du; $m9_build_du; "
  printf '%s' "\$left=@(\$targets | Where-Object { Test-Path \$_ } | ForEach-Object { Get-Item \$_ -Force -ErrorAction SilentlyContinue } | ForEach-Object { \$_.FullName }); if (Test-Path \$wv) { \"stale (outside C:\\HistqQA, not removed; compare with S3): \$wv (\$((Get-Item \$wv).LastWriteTime.ToString('s')))\" }; "
  printf '%s\n' "if (\$left.Count -gt 0) { \"not clean: \$(\$left -join ', ')\"; exit 1 }; if (\$sshdBad) { 'not clean: sshd is not Stopped, Manual'; exit 1 }; 'clean'; exit 0"
  echo "  C4 the build output (only after exit-m10 passed and its results are recorded, and only when no other session"
  echo "     builds in $m8_vm): the VM's diskUsedGB (vmpal_get_vm) before and after; the package caches under"
  echo "     C:\\Build\\Histq (nuget and the others) stay:"
  printf '     ps:    %s\n' "${m9_rm}Remove-QaTree @(Get-ChildItem -Directory -Recurse -Force C:\\Build\\Histq\\src\\windows -Include bin, obj -ErrorAction SilentlyContinue | ForEach-Object { \$_.FullName }); Remove-QaTree C:\\Build\\Histq\\out; $m9_build_du; (Get-ChildItem -Directory C:\\Build\\Histq | ForEach-Object { \$_.Name }) -join ', '"
  echo "  C5 (Mac) the lock released (rm ~/.vmpal-locks/windows.lock) and the VM stopped (vmpal_stop_vm, not force) if"
  echo "     this session started it; rm -rf '$dir-incoming'; once the numbers are recorded, the captures and the Mac's"
  echo "     fixture folders go too (they never leave the QA machines for good):"
  echo "     find '$dir' -maxdepth 2 -name 'ai-bodies*' -prune -exec rm -rf {} + && rm -rf \"\$HOME/Downloads/HistqQA-data/\"m10-*"
  echo
  exit_m10_manual
}

# exit_m10_real_clicks <dir>: the real-click session on the Debug build (printed between the blocks).
exit_m10_real_clicks() {
  local state='C:\HistqQA\state\m10-click' root='C:\HistqQA\m10\m10-click'
  echo
  echo "Real clicks (after the debug rows, on the Debug build; vmpal_tree before every click, mask on for clicks and"
  echo "  typing; vm-install stops every running Histq, so finish here before R2). Start the session line in the"
  echo "  background (timeoutSeconds 10800; it ends when the window closes):"
  printf '  session:  %s' "${m9_rm}\$g='C:\\Program Files\\Git\\cmd\\git.exe'; \$r='$root'; Remove-QaTree \$r, $state; "
  printf '%s' "Expand-Archive -Force C:\\HistqQA\\data\\fx-ops.zip \$r; & \$g -C \"\$r\\ops\" update-index -q --refresh; "
  printf '%s' "New-Item -ItemType Directory -Force $state | Out-Null; [IO.File]::WriteAllText('$state\\preferences.json', '{\"autoFetchMinutes\":0,\"terminalOpenWithNewTab\":true}'); "
  printf '%s\n' "\$code=(Start-Process -FilePath C:\\HistqQA\\builds\\arm64\\Histq.exe -ArgumentList '-HistqStateDir','$state','-HistqOpen',\"\$r\\ops\" -Wait -PassThru).ExitCode; \"exit=\$code\""
  echo "  children: (Histq's descendants, written to $m10_out\\click-children.txt for the \"left\" line)"
  printf '            %s\n' "\$all=@(Get-CimInstance Win32_Process); \$ids=@(Get-Process Histq -ErrorAction SilentlyContinue | ForEach-Object { \$_.Id }); \$found=@(); do { \$next=@(\$all | Where-Object { (\$ids -contains \$_.ParentProcessId) -and (\$found -notcontains \$_.ProcessId) }); \$found += @(\$next | ForEach-Object { \$_.ProcessId }); \$ids=@(\$next | ForEach-Object { \$_.ProcessId }) } while (\$next.Count -gt 0); \$all | Where-Object { \$found -contains \$_.ProcessId } | ForEach-Object { \"child \$(\$_.Name) \$(\$_.ProcessId) parent \$(\$_.ParentProcessId)\" }; New-Item -ItemType Directory -Force $m10_out | Out-Null; [IO.File]::WriteAllLines('$m10_out\\click-children.txt', [string[]]@(\$found | ForEach-Object { [string]\$_ }))"
  echo "  left:     (after File > Exit; expect \"none left of n\", n >= 2: the shell and its ping)"
  printf '            %s\n' "\$ids=@(Get-Content $m10_out\\click-children.txt -ErrorAction Stop | Where-Object { \$_ }); \$left=@(\$ids | Where-Object { Get-Process -Id \$_ -ErrorAction SilentlyContinue }); if (\$left.Count -gt 0) { \"left: \$(\$left -join ', ')\"; exit 1 }; \"none left of \$(\$ids.Count)\"; exit 0"
  echo "  clipboard: (prints only True or False, never the clipboard) \"clipboard holds histq-copy-1: \$((Get-Clipboard -Raw) -match 'histq-copy-1')\""
  echo "  after:    the clipboard cleared (cmd /c \"echo off| clip\") and the session's crash.log read (expect no output):"
  printf '            %s\n' "Get-Content $state\\Logs\\crash.log -ErrorAction SilentlyContinue"
  echo "  The list (record each, with the keyboard layout):"
  exit_m10_clicks
}

# exit_m10_file <run-folder> <file>: the probe file as fetched (Probes/<file>, a literal "Probes\<file>" or <file>);
# the first form when none exists.
exit_m10_file() {
  local found
  for found in "$1/Probes/$2" "$1/Probes\\$2" "$1/$2"; do
    if [ -f "$found" ]; then
      printf '%s\n' "$found"
      return
    fi
  done
  printf '%s\n' "$1/Probes/$2"
}

# exit_m10_probe <kind> <run-folder> [<file> <shell>]: the M10 rows exit-m10 grades itself. shell: the probe file's
# shell is the planned one (cmd: cmd.exe; login: powershell.exe or pwsh.exe). gate-info: the login shell's spike ran to
# its end (failedStep none, crash false, 0 non-origin requests and dropped messages; its T1 numbers INFO, its verdict
# not graded). open: terminal-open.json ok on the login shell. ws: open, then terminal-webview2.json's processes >= 1
# and workingSetBytes > 0 (INFO: the MB). Exits 1 on a FAIL.
exit_m10_probe() {
  python3 -I - "$@" <<'PY'
import json
import math
import os
import re
import sys

kind, folder = sys.argv[1], sys.argv[2]
failed = False
MISSING = object()


def v(value, limit=200):
    text = "null" if value is None else re.sub(r"[\x00-\x1f\x7f]", " ", str(value))
    return text if len(text) <= limit else text[:limit] + "..."


def show(value):
    if value is MISSING:
        return "missing"
    if value is None or isinstance(value, (bool, int, float)):
        return json.dumps(value)
    return type(value).__name__


def check(ok, text):
    global failed
    print(f"{'PASS' if ok else 'FAIL'}  {text}")
    failed = failed or not ok


def integer(value):
    return isinstance(value, int) and not isinstance(value, bool) and value >= 0


def number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value) and value >= 0


def load(name):
    for path in (os.path.join(folder, "Probes", name), os.path.join(folder, "Probes\\" + name),
                 os.path.join(folder, name)):
        if os.path.isfile(path):
            try:
                with open(path, encoding="utf-8-sig") as f:
                    probe = json.load(f)
            except (OSError, ValueError):
                probe = None
            check(isinstance(probe, dict), f"{name} is a readable JSON object")
            return probe if isinstance(probe, dict) else None
    check(False, f"{name} in the run folder (Probes/{name})")
    return None


def shell(probe, name, want):
    got = probe.get("shell", MISSING)
    allowed = ("cmd.exe",) if want == "cmd" else ("powershell.exe", "pwsh.exe")
    ok = isinstance(got, str) and got.lower() in allowed
    check(ok, f"{name}'s shell {v(got) if isinstance(got, str) else show(got)} is the planned {want} ({' or '.join(allowed)})")


if kind == "shell":
    name, want = sys.argv[3], sys.argv[4]
    probe = load(name)
    if probe is not None:
        shell(probe, name, want)
elif kind == "gate-info":
    probe = load("terminal-gate.json")
    if probe is not None:
        shell(probe, "terminal-gate.json", "login")
        step = probe.get("failedStep")
        check(step is None, f"failedStep none: {v(step)}")
        check(probe.get("crash", MISSING) is False, f"crash false: {show(probe.get('crash', MISSING))}")
        for key in ("nonOriginRequests", "droppedMessages"):
            value = probe.get(key, MISSING)
            check(integer(value) and value == 0, f"{key} == 0: {show(value)}")
        for key in ("ok", "echoMedianMs", "echoP95Ms", "hostShellEchoMedianMs", "hostShellEchoP95Ms", "firstPromptMs",
                    "firstPromptWarmMs", "catDoneMs", "catHostSentinelMs", "maxHostFrameGapMs", "maxPageFrameGapMs",
                    "renderer"):
            value = probe.get(key, MISSING)
            print(f"INFO  {key}: {v(value) if isinstance(value, str) else show(value)}")
elif kind in ("open", "ws"):
    opened = load("terminal-open.json")
    if opened is not None:
        check(opened.get("ok") is True, f"terminal-open.json ok true: {show(opened.get('ok', MISSING))}"
              + (f", error {v(opened.get('error'))}" if opened.get("error") is not None else ""))
        shell(opened, "terminal-open.json", "login")
        idle = opened.get("openToIdleMs", MISSING)
        check(number(idle), f"openToIdleMs a number: {show(idle)}")
    if kind == "ws":
        ws = load("terminal-webview2.json")
        if ws is not None:
            count, size = ws.get("processes", MISSING), ws.get("workingSetBytes", MISSING)
            check(integer(count) and count >= 1, f"processes >= 1: {show(count)}")
            check(integer(size) and size > 0, f"workingSetBytes > 0: {show(size)}")
            check(ws.get("histqRunning") is True, f"Histq still running at the sample: {show(ws.get('histqRunning', MISSING))}")
            if integer(size):
                print(f"INFO  terminal WebView2 working set: {size / 1048576:.1f} MB in {show(count)} process(es)")
            for key in ("browserProcesses", "namedProcesses", "otherStateProcesses", "otherStateWorkingSetBytes"):
                print(f"INFO  {key}: {show(ws.get(key, MISSING))}")
else:
    print(f"qa-data: unknown exit-m10 probe kind {kind}", file=sys.stderr)
    sys.exit(2)
sys.exit(1 if failed else 0)
PY
}

# exit_m10_check <kind> <path> <shell> <probe> <check> <fields> <spec> <canary>: one run's check (see exit_m10_runs);
# exits 1 on a FAIL. A card run is graded as exit-m9 grades it (its ident first); every other run: no crash.log, then
# its graders, each in its own subshell (a die ends only that one).
exit_m10_check() {
  local kind="$1" path="$2" shell="$3" probe="$4" check="$5" fields="$6" spec="$7" canary="$8" rc=0 file
  if [ "$kind" = card ]; then
    exit_m9_check "$check" "$path" "$fields" "$spec" "$canary"
    return
  fi
  if [ -e "$path/Logs/crash.log" ] || [ -e "$path/Logs\\crash.log" ]; then
    echo "FAIL  the run folder holds Logs/crash.log"
    rc=1
  else
    echo "PASS  no Logs/crash.log in the run folder"
  fi
  case "$kind" in
    case)
      (exit_m10_probe shell "$path" "$probe" "$shell") || rc=1
      (check_terminal "$path" --case "${check#case:}") || rc=1 ;;
    spike)
      (exit_m10_probe shell "$path" "$probe" "$shell") || rc=1
      (check_terminal_gate "$path") || rc=1 ;;
    spike-info) (exit_m10_probe gate-info "$path") || rc=1 ;;
    perf)
      (exit_m10_probe open "$path") || rc=1
      file="$(exit_m10_file "$path" "$probe")"
      if [ -f "$file" ]; then
        (exit_m8_probe ident "$file" "$fields" && exit_m4_check "$check" "$file" "$spec") || rc=1
      else
        echo "FAIL  $probe in the run folder (Probes/$probe)"
        rc=1
      fi ;;
    ws) (exit_m10_probe ws "$path") || rc=1 ;;
    *) die "unknown exit-m10 kind '$kind'" ;;
  esac
  return "$rc"
}

exit_m10() {
  local dir="" canary="$HOME/Downloads/HistqQA-probes/m9/canary.txt" fixtures="$HOME/Downloads/HistqQA-data/m10-exit"
  while [ $# -gt 0 ]; do
    case "$1" in
      --canary)
        [ $# -ge 2 ] || usage
        canary="$2"
        shift 2
        ;;
      --fixtures)
        [ $# -ge 2 ] || usage
        fixtures="$2"
        shift 2
        ;;
      -*) usage ;;
      *)
        [ -z "$dir" ] || usage
        dir="$1"
        shift
        ;;
    esac
  done
  [ -n "$dir" ] || usage
  [ -d "$dir" ] || { echo "qa-data: no such folder: $dir" >&2; exit 2; }
  local expected="" cards=() entry base unknown="" passed=0 failures="" total=0
  local name block kind setup shell probe check fields rest spec path
  while IFS='|' read -r name block kind rest; do
    [ -n "$name" ] || continue
    expected="$expected $name"
    [ "$kind" != card ] || cards+=("$name")
  done < <(exit_m10_runs)
  # Only this plan's entries, each a folder (not a link): a stale or misnamed one is never graded, so the folder is
  # refused.
  while IFS= read -r entry; do
    base="${entry##*/}"
    if [ "$base" = .DS_Store ]; then
      echo "WARN  ignored: $base"
    elif ! has_word "$base" "$expected" || [ -L "$entry" ] || [ ! -d "$entry" ]; then
      unknown="$unknown $base"
    fi
  done < <(find "$dir" -mindepth 1 -maxdepth 1)
  if [ -n "$unknown" ]; then
    echo "FAIL  not from exit-m10-plan's list (stale or misnamed, never graded):$unknown"
    echo "exit-m10: FAIL, $dir refused: empty it and copy the run's files again"
    exit 1
  fi
  echo "== canary-pairing ($canary with $fixtures/fx-ai-canary.zip)"
  exit_m9_row canary-pairing exit_m9_pairing "$fixtures" "$canary" fx-ai-canary.zip:ai-canary
  while IFS='|' read -r name block kind setup shell probe check fields rest <&3; do
    [ -n "$name" ] || continue
    spec=""
    if [ "$rest" != - ]; then
      spec="${rest#*|}"
      spec="${spec%%|*}"
    fi
    path="$dir/$name"
    echo "== $name ($block, $kind, ${setup}, shell $shell, check $check)"
    if [ ! -d "$path" ]; then
      total=$((total + 1))
      echo "FAIL  $name: missing $path"
      failures="$failures $name"
      continue
    fi
    # A subshell: a FAIL (exit 1, or die in a checker) ends only this run's check.
    exit_m9_row "$name" eval '(exit_m10_check "$kind" "$path" "$shell" "$probe" "$check" "$fields" "$spec" "$canary")'
  done 3< <(exit_m10_runs)
  # The standing canary over the whole run: every file of every run, each card run's folder with its one probe,
  # nonStub 0 and its captures numbered 1..stubAnswered (the terminal runs' folders hold no AI probe: not named).
  echo "== canary-whole-run (check-ai-canary --whole-run over every file in $dir, the card runs' folders named)"
  exit_m9_row canary-whole-run eval '(check_ai_canary --whole-run "$dir" "$canary" "${cards[@]}")'
  # Every file of the folder once more: no key or token text anywhere.
  echo "== leak-grep (every file in $dir)"
  exit_m9_row leak-grep eval '(leak_grep "$dir")'
  echo
  if [ -n "$failures" ]; then
    echo "exit-m10: FAIL, $passed of $total passed; failed:$failures"
  else
    echo "exit-m10: PASS, $passed of $total passed"
  fi
  exit_m10_manual
  [ -z "$failures" ]
}

[ $# -ge 1 ] || usage
command="$1"
shift
case "$command" in
  fixtures) fixtures "$@" ;;
  perf-fixtures) perf_fixtures "$@" ;;
  check-tool) check_tool "$@" ;;
  check-conflict) check_conflict "$@" ;;
  check-conflict-writes) check_conflict_writes "$@" ;;
  check-rebase) check_rebase "$@" ;;
  check-activity) check_activity "$@" ;;
  check-longline) check_longline "$@" ;;
  check-ssh) check_ssh "$@" ;;
  check-oprun) check_oprun "$@" ;;
  remote-ssh) remote_ssh "$@" ;;
  check-fetch) check_fetch "$@" ;;
  check-autofetch) check_autofetch "$@" ;;
  check-hints) check_hints "$@" ;;
  check-trust) check_trust "$@" ;;
  check-push) check_push "$@" ;;
  check-signin) check_signin "$@" ;;
  check-ai) check_ai "$@" ;;
  ai-fixture) ai_fixture "$@" ;;
  check-ai-chat) check_ai_chat "$@" ;;
  check-ai-canary) check_ai_canary "$@" ;;
  check-avatars) check_avatars "$@" ;;
  check-pr) check_pr "$@" ;;
  leak-grep) leak_grep "$@" ;;
  persist-profile) persist_profile "$@" ;;
  pr-stub-repo) pr_stub_repo "$@" ;;
  check-sync) check_sync "$@" ;;
  check-toasts) check_toasts "$@" ;;
  check-html) check_html "$@" ;;
  check-terminal-gate) check_terminal_gate "$@" ;;
  check-terminal) check_terminal "$@" ;;
  check-layout) check_layout "$@" ;;
  check-shortcuts) check_shortcuts "$@" ;;
  check-prefs-live) check_prefs_live "$@" ;;
  check-settings) check_settings "$@" ;;
  check-palette) check_palette "$@" ;;
  check-diff) check_diff "$@" ;;
  check-graph) check_graph "$@" ;;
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
  exit-m7) exit_m7 "$@" ;;
  exit-m7-plan) exit_m7_plan "$@" ;;
  exit-m7-script) exit_m7_script "$@" ;;
  exit-m8) exit_m8 "$@" ;;
  exit-m8-plan) exit_m8_plan "$@" ;;
  exit-m9) exit_m9 "$@" ;;
  exit-m9-plan) exit_m9_plan "$@" ;;
  exit-m10) exit_m10 "$@" ;;
  exit-m10-plan) exit_m10_plan "$@" ;;
  exit-m10-script) exit_m10_script "$@" ;;
  *) usage ;;
esac
