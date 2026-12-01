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
set -euo pipefail

die() { echo "qa-data: $*" >&2; exit 1; }
usage() {
  echo "usage: qa-data.sh fixtures [out] [name...] | perf-fixtures [out] | check-tool <tool-walk.json> <limitMs>" \
    "| check-oprun <op-run.json> | check-rows <fixture> <rows.json> | check-scroll <scroll.json|diffscroll.json> | dump <n> [out]" \
    "| check <spike.json> [n] | exit-m4 <results-dir> | exit-m4-plan [results-dir]" >&2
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
        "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"
    ),
    "photo2.jpg": (
        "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"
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
    printf '$f="$env:USERPROFILE\\Downloads\\Histq-win-<RUN>\\<RUN>"; & $f\\vm-install.ps1 -Folder $f\\app -Wait -AppArgs %s\n' \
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

[ $# -ge 1 ] || usage
command="$1"
shift
case "$command" in
  fixtures) fixtures "$@" ;;
  perf-fixtures) perf_fixtures "$@" ;;
  check-tool) check_tool "$@" ;;
  check-oprun) check_oprun "$@" ;;
  check-rows) check_rows "$@" ;;
  check-scroll) check_scroll "$@" ;;
  dump) dump "$@" ;;
  check) check "$@" ;;
  exit-m4) exit_m4 "$@" ;;
  exit-m4-plan) exit_m4_plan "$@" ;;
  *) usage ;;
esac
