#!/usr/bin/env bash
# Data and checks for the Windows QA runs (the phase 5 spike, the M2 exit), run on the Mac.
#
# Usage:
#   windows/scripts/qa-data.sh fixtures [out]
#       Builds scripts/make-fixtures.sh's repos (--big 200000 --portable) in a temp folder and zips the graph fixture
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
set -euo pipefail

die() { echo "qa-data: $*" >&2; exit 1; }
usage() {
  echo "usage: qa-data.sh fixtures [out] | check-rows <fixture> <rows.json> | check-scroll <scroll.json|diffscroll.json>" \
    "| dump <n> [out] | check <spike.json> [n]" >&2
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
  [ $# -le 1 ] || usage
  local out="${1:-$HOME/Downloads/HistqQA-data}"
  mkdir -p "$out"
  qa_tmp="$(mktemp -d "${TMPDIR:-/tmp}/histq-qa-fixtures.XXXXXX")"
  "$repo_root/scripts/make-fixtures.sh" "$qa_tmp/fx" --big 200000 --portable >/dev/null
  mv "$qa_tmp/fx/big" "$qa_tmp/fx/big-200k"
  # The sidebar's folder tree (topic > a, topic > b > c; release > 1.0), at commits other refs keep anyway (none of
  # series' own, which hiding series must still hide).
  local graph=(env GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 git -C "$qa_tmp/fx/graph")
  "${graph[@]}" branch topic/a feature~1
  "${graph[@]}" branch topic/b/c v0.1
  "${graph[@]}" tag release/1.0 'v1.0^{commit}'
  diff_fixture "$qa_tmp/fx/diff"
  images_fixture "$qa_tmp/fx/images"
  wip_fixture "$qa_tmp/fx/wip"
  local name
  for name in graph big-200k diff images wip; do
    rm -f "$out/fx-$name.zip.partial"
    ditto -c -k --norsrc --noextattr --keepParent "$qa_tmp/fx/$name" "$out/fx-$name.zip.partial"
    mv "$out/fx-$name.zip.partial" "$out/fx-$name.zip"
    echo "$out/fx-$name.zip"
  done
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

[ $# -ge 1 ] || usage
command="$1"
shift
case "$command" in
  fixtures) fixtures "$@" ;;
  check-rows) check_rows "$@" ;;
  check-scroll) check_scroll "$@" ;;
  dump) dump "$@" ;;
  check) check "$@" ;;
  *) usage ;;
esac
