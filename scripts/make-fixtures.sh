#!/usr/bin/env bash
# Builds Histq's git fixture repos, deterministic and isolated from the user's git config.
#
# Usage: scripts/make-fixtures.sh <dir> [--big N [--many-refs]] [--perf-extra] [--portable]
#
#   <dir>/graph            branches, merges, tags, stashes, remote, worktree, WIP (HEAD = main)
#   <dir>/graph-origin.git bare remote of graph (graph's origin = ../graph-origin.git)
#   <dir>/graph-wt         linked worktree of graph on branch wt (not built with --portable)
#   <dir>/conflict         main merging feature, stopped with 3 conflicted files
#   <dir>/conflict-rebase  feature rebasing onto main, stopped with the same 3 conflicts
#   <dir>/conflict-pr      clean main, no local feature: origin/feature conflicts with main in 3 files
#   <dir>/conflict-pr-origin.git bare remote of conflict-pr: main, feature, refs/pull/1/head = feature
#   <dir>/expected/        expected results (long-A1-B2-AB3.txt)
#   <dir>/big              --big N: N commits (linear plus merges) via git fast-import
#   <dir>/many-refs        --many-refs (needs --big): APFS clone of big plus 500 local branches (200 with an upstream),
#                          5,000 refs/remotes/origin/* and 2,000 tags (500 annotated) spread over the history; origin =
#                          ../many-refs-origin.git, which does not exist (no fetch can prune the remote branches)
#   --perf-extra (the UX latency benchmark's large-content fixtures, CONTRIBUTING.md):
#   <dir>/deep-file        src/Engine.swift, 20,000 lines changed by 5,000 commits (20 scattered lines each), renamed
#                          from src/OldEngine.swift 1,000 commits before HEAD (git fast-import)
#   <dir>/big-file         Sources/Big.swift, exactly 2,000,000 bytes of Swift, one line changed in HEAD
#   <dir>/big-conflict     main merging feature, stopped on Sources/Conflict.swift (under 2,000,000 bytes, UU) with
#                          200 conflict regions
#   <dir>/long-line        data/long.json, one line of JSON (1,000,000 bytes with its newline), one value changed
#                          in HEAD
#   <dir>/many-files       HEAD adds 50,000 small files under pkgNN/modNN/ (git fast-import)
#
# --portable skips graph-wt so extensions.relativeWorktrees is never set (git < 2.48 refuses it).
#
# Safety: refuses an empty argument, /, $HOME, and any existing non-empty folder without the
# marker file .histq-fixtures. It deletes only the subfolders listed above (and .home).
set -euo pipefail

die() { echo "make-fixtures: $*" >&2; exit 1; }
usage() { echo "usage: make-fixtures.sh <dir> [--big N [--many-refs]] [--perf-extra] [--portable]" >&2; exit 2; }

dir="" npos=0 big="" portable=0 perf_extra=0 many_refs=0
while [ $# -gt 0 ]; do
  case "$1" in
    --big) [ $# -ge 2 ] || usage; big="$2"; shift 2 ;;
    --perf-extra) perf_extra=1; shift ;;
    --many-refs) many_refs=1; shift ;;
    --portable) portable=1; shift ;;
    -h|--help) usage ;;
    -?*) usage ;;
    *) dir="$1"; npos=$((npos + 1)); shift ;;
  esac
done
[ "$npos" -eq 1 ] || usage
[ -n "$dir" ] || die "refusing an empty folder argument"
if [ -n "$big" ]; then
  case "$big" in *[!0-9]*) die "--big needs a positive number" ;; esac
  [ "$big" -gt 0 ] || die "--big needs a positive number"
fi
[ "$many_refs" -eq 0 ] || [ -n "$big" ] || die "--many-refs needs --big"

# ---- Safety guard (runs before anything is written) ----
MARKER=".histq-fixtures"
real_home=""
if [ -n "${HOME:-}" ] && [ -d "$HOME" ]; then real_home="$(cd "$HOME" && pwd -P)"; fi

if [ -e "$dir" ] || [ -L "$dir" ]; then
  [ -d "$dir" ] || die "not a folder: $dir"
  root="$(cd "$dir" && pwd -P)"
  [ "$root" != "/" ] || die "refusing /"
  [ -z "$real_home" ] || [ "$root" != "$real_home" ] || die "refusing \$HOME"
  if [ -n "$(ls -A "$root")" ] && { [ ! -f "$root/$MARKER" ] || [ -L "$root/$MARKER" ]; }; then
    die "refusing non-empty folder without $MARKER: $root"
  fi
else
  mkdir -p "$dir"
  root="$(cd "$dir" && pwd -P)"
  [ "$root" != "/" ] || die "refusing /"
  [ -z "$real_home" ] || [ "$root" != "$real_home" ] || die "refusing \$HOME"
fi
: > "$root/$MARKER"

rm -rf "${root:?}/graph" "${root:?}/graph-origin.git" "${root:?}/graph-wt" \
  "${root:?}/conflict" "${root:?}/conflict-rebase" "${root:?}/conflict-pr" "${root:?}/conflict-pr-origin.git" \
  "${root:?}/expected" "${root:?}/.home"
if [ -n "$big" ]; then rm -rf "${root:?}/big"; fi
if [ "$many_refs" -eq 1 ]; then rm -rf "${root:?}/many-refs"; fi
if [ "$perf_extra" -eq 1 ]; then
  rm -rf "${root:?}/deep-file" "${root:?}/big-file" "${root:?}/big-conflict" "${root:?}/long-line" \
    "${root:?}/many-files"
fi

# ---- Isolation ----
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES \
  GIT_COMMON_DIR GIT_NAMESPACE GIT_CEILING_DIRECTORIES GIT_CONFIG GIT_CONFIG_PARAMETERS \
  GIT_TEMPLATE_DIR GIT_SEQUENCE_EDITOR XDG_CONFIG_HOME
mkdir -p "$root/.home"
export HOME="$root/.home" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
export GIT_EDITOR=true GIT_TERMINAL_PROMPT=0 TZ=UTC LC_ALL=C
export GIT_AUTHOR_NAME="Histq Fixture" GIT_AUTHOR_EMAIL="fixture@histq.invalid"
export GIT_COMMITTER_NAME="Histq Fixture" GIT_COMMITTER_EMAIL="fixture@histq.invalid"
export GIT_CONFIG_COUNT=6 \
  GIT_CONFIG_KEY_0=init.defaultBranch GIT_CONFIG_VALUE_0=main \
  GIT_CONFIG_KEY_1=commit.gpgSign GIT_CONFIG_VALUE_1=false \
  GIT_CONFIG_KEY_2=tag.gpgSign GIT_CONFIG_VALUE_2=false \
  GIT_CONFIG_KEY_3=core.autocrlf GIT_CONFIG_VALUE_3=false \
  GIT_CONFIG_KEY_4=gc.auto GIT_CONFIG_VALUE_4=0 \
  GIT_CONFIG_KEY_5=advice.detachedHead GIT_CONFIG_VALUE_5=false

# Fixed, increasing dates: one hour per commit from 2026-01-01 00:00 UTC.
T0=1767225600
n=0
tick() {
  n=$((n + 1))
  export GIT_AUTHOR_DATE="$((T0 + n * 3600)) +0000" GIT_COMMITTER_DATE="$((T0 + n * 3600)) +0000"
}
commit() { tick; git commit -q -m "$1"; }

# The repo's own identity (task 2.3 checks a profile wins over it) and signing off.
local_config() {
  git config user.name "Fixture Local"
  git config user.email "local@histq.invalid"
  git config commit.gpgSign false
  git config tag.gpgSign false
}

app_swift() { # $1 = count value, $2 = 1 to add the unstaged block
  cat <<'EOF'
import Foundation

/* Histq fixture source.
   A block comment over
   several lines. */
struct Greeter {
    let name: String
EOF
  printf '    var count: Int = %s\n' "$1"
  cat <<'EOF'

    func greet() -> String {
        return "Hello, \(name)!"
    }
}

// MARK: - Helpers

func scaled(_ value: Double) -> Double {
    value * 2.5
}

let limits = [1, 2, 3, 0x1F]

enum Mode: String {
    case fast = "fast"
    case slow = "slow"
}

func main() {
    let greeter = Greeter(name: "Histq")
    print(greeter.greet())
EOF
  if [ "$2" = 1 ]; then
    cat <<'EOF'
    let ratio = 3.14
    let label = "ratio"
    print(label, ratio)
    print("done", 0b1010)
EOF
  fi
  cat <<'EOF'
    if greeter.count > 10 {
        print("count: \(greeter.count)")
    }
}
EOF
}

readme() { # $1 = 1 for the WIP version (2 lines replaced)
  printf '# Graph fixture\n\nThis repo exercises the Histq commit graph.\n'
  if [ "$1" = 1 ]; then
    printf 'It has merges, tags, stashes and a remote (edited).\nIt also has a worktree (edited).\n'
  else
    printf 'It has merges, tags, stashes and a remote.\nIt also has a worktree.\n'
  fi
  printf '\nEnd of file.\n'
}

make_graph() (
  n=0
  git init -q "$root/graph"
  cd "$root/graph"
  local_config

  mkdir -p src docs
  readme 0 > README.md
  app_swift 42 0 > src/app.swift
  printf 'alpha\nbeta\ngamma\ndelta\nepsilon\n' > old-name.txt
  printf 'first line\nsecond line\nlast line without newline' > no-newline.txt
  printf '\211PNG\r\n\032\n\000\001\002\003\004\005\006\007' > image.bin
  git add -A
  commit "Initial commit"

  printf '# Guide\n\nHow to use the fixture.\n' > docs/guide.md
  git add docs/guide.md
  commit "Add guide"
  git tag v0.1

  git switch -q -c develop
  printf 'struct Config {\n    var debug = false\n}\n' > src/config.swift
  git add src/config.swift
  commit "Add config"
  printf 'struct Config {\n    var debug = false\n    var verbose = true\n}\n' > src/config.swift
  git add src/config.swift
  commit "Add verbose flag"

  git switch -q -c feature
  printf 'func feature() {}\n' > src/feature.swift
  git add src/feature.swift
  commit "Start feature"
  printf 'func feature() {\n    print("feature")\n}\n' > src/feature.swift
  git add src/feature.swift
  commit "Finish feature"

  git switch -q develop
  tick
  git merge -q --no-ff -m "Merge branch 'feature' into develop" feature
  printf '# Changelog\n\n- feature\n' > CHANGELOG.md
  git add CHANGELOG.md
  commit "Add changelog"

  git switch -q main
  printf '# Guide\n\nHow to use the fixture.\n\nSee README.md.\n' > docs/guide.md
  git add docs/guide.md
  commit "Link README from guide"

  # stash@{1}: plain stash based on this main commit.
  printf '# Guide\n\nHow to use the fixture (stashed edit).\n\nSee README.md.\n' > docs/guide.md
  tick
  git stash push -q -m "guide tweaks"

  tick
  git merge -q --no-ff -m "Merge branch 'develop'" develop
  tick
  git tag -a v1.0 -m "Release 1.0"

  git switch -q -c series
  for i in 1 2 3 4 5; do
    printf 'step %s\n' "$i" > "docs/step-$i.md"
    git add "docs/step-$i.md"
    commit "Series step $i"
  done

  git switch -q main
  printf '1.0.1\n' > VERSION
  git add VERSION
  commit "Bump version"

  # origin: main in sync, develop ahead by 1, feature behind by 1.
  git init -q --bare "$root/graph-origin.git"
  git remote add origin ../graph-origin.git
  git push -q -u origin main develop feature
  git switch -q feature
  printf 'func feature() {\n    print("feature v2")\n}\n' > src/feature.swift
  git add src/feature.swift
  commit "Polish feature (pushed)"
  git push -q origin feature
  git reset -q --hard HEAD~1
  git switch -q develop
  printf '# Changelog\n\n- feature\n- verbose flag\n' > CHANGELOG.md
  git add CHANGELOG.md
  commit "Update changelog (not pushed)"
  git switch -q main

  if [ "$portable" -eq 0 ]; then
    git worktree add -q --relative-paths -b wt ../graph-wt develop
    printf '# Changelog\n\n- feature\n- verbose flag\n- worktree edit\n' > "$root/graph-wt/CHANGELOG.md"
  fi

  # stash@{0}: with -u (has a third parent holding scratch.txt), based on main's tip.
  printf '1.0.2\n' > VERSION
  printf 'scratch\n' > scratch.txt
  tick
  git stash push -q -u -m "scratch with untracked"

  # WIP on main.
  app_swift 7 0 > src/app.swift
  git add src/app.swift                       # staged hunk: count 42 -> 7
  app_swift 7 1 > src/app.swift               # unstaged hunk: 4 added lines
  printf 'staged new file\n' > staged.txt
  git add staged.txt                          # staged add
  git mv old-name.txt new-name.txt            # staged rename
  readme 1 > README.md                        # unstaged: 2 lines replaced (4 changed lines)
  printf 'first line\nsecond line edited\nlast line still without newline' > no-newline.txt
  printf '\211PNG\r\n\032\n\000\011\012\013\014\015\016\017' > image.bin   # unstaged binary
  printf 'untracked\n' > untracked.txt
  printf 'a file named -rf\n' > ./-rf          # untracked, name starts with a dash
)

long_txt() { # $1 = base | main | feature
  local i line
  for ((i = 1; i <= 100; i++)); do
    line="line $i: nội dung gốc"
    case "$1:$i" in
      main:10 | main:40 | main:55 | main:70) line="line $i: nội dung main" ;;
      feature:10 | feature:20 | feature:40 | feature:70) line="line $i: nội dung feature" ;;
    esac
    printf '%s\n' "$line"
  done
}

conflict_base() ( # $1 = repo folder; same commits (same hashes) every call
  n=100
  git init -q "$1"
  cd "$1"
  local_config
  long_txt base > long.txt
  printf 'This file is deleted on feature\nand modified on main.\n' > gone.txt
  git add -A
  commit "Base"

  git switch -q -c feature
  long_txt feature > long.txt
  git rm -q gone.txt
  printf 'add.txt from feature\n' > add.txt
  git add -A
  commit "Feature changes"

  git switch -q main
  long_txt main > long.txt
  printf 'This file is deleted on feature\nand modified on main (edited).\n' > gone.txt
  printf 'add.txt from main\n' > add.txt
  git add -A
  commit "Main changes"
)

unmerged_count() { git -C "$1" diff --name-only --diff-filter=U | wc -l | tr -d ' '; }

make_conflict() (
  conflict_base "$root/conflict"
  cd "$root/conflict"
  git merge --no-edit feature > /dev/null 2>&1 || true
  [ -f .git/MERGE_HEAD ] || die "conflict: merge did not stop"
  [ "$(unmerged_count .)" = 3 ] || die "conflict: expected 3 unmerged paths"
)

make_conflict_rebase() (
  conflict_base "$root/conflict-rebase"
  cd "$root/conflict-rebase"
  git switch -q feature
  git rebase main > /dev/null 2>&1 || true
  [ -d .git/rebase-merge ] || die "conflict-rebase: rebase did not stop"
  [ "$(unmerged_count .)" = 3 ] || die "conflict-rebase: expected 3 unmerged paths"
)

# A pull request (feature into main) that conflicts: the clone sits on a clean main, feature exists only on
# origin (as the branch and as GitHub's refs/pull/1/head), so resolving it has to check feature out first.
make_conflict_pr() (
  conflict_base "$root/conflict-pr"
  cd "$root/conflict-pr"
  git init -q --bare "$root/conflict-pr-origin.git"
  git remote add origin ../conflict-pr-origin.git
  git push -q -u origin main
  git push -q origin feature feature:refs/pull/1/head
  git branch -q -D feature
)

# A = main (ours, stage 2), B = feature (theirs, stage 3). Conflicts: #1 line 10, #2 line 40,
# #3 line 70. One-sided changes applied: line 20 (feature), line 55 (main).
make_expected() {
  mkdir -p "$root/expected"
  local i
  for ((i = 1; i <= 100; i++)); do
    case "$i" in
      10 | 55) printf 'line %s: nội dung main\n' "$i" ;;
      20 | 40) printf 'line %s: nội dung feature\n' "$i" ;;
      70) printf 'line %s: nội dung main\nline %s: nội dung feature\n' "$i" "$i" ;;
      *) printf 'line %s: nội dung gốc\n' "$i" ;;
    esac
  done > "$root/expected/long-A1-B2-AB3.txt"
}

# N commits: every 10 commits a side commit (refs/heads/topic) forks off main and is merged
# back 4 commits later; all others are linear commits on main.
make_big() (
  git init -q "$root/big"
  cd "$root/big"
  local_config
  awk -v total="$1" -v t0="$T0" 'BEGIN {
    head = 0; side = 0
    for (i = 1; i <= total; i++) {
      kind = "main"
      if (i % 10 == 5 && head && i + 4 <= total) kind = "side"
      else if (i % 10 == 9 && side) kind = "merge"
      print "commit refs/heads/" (kind == "side" ? "topic" : "main")
      print "mark :" i
      ts = t0 + i * 60
      print "author Big History <big@histq.invalid> " ts " +0000"
      print "committer Big History <big@histq.invalid> " ts " +0000"
      msg = (kind == "merge" ? "Merge topic " side : "Commit " i)
      print "data " length(msg); print msg
      if (head) print "from :" head
      if (kind == "merge") print "merge :" side
      content = "commit " i "\n"
      print "M 644 inline src/f" (i % 97) ".txt"
      print "data " length(content); printf "%s\n", content
      if (kind == "side") side = i
      else { head = i; if (kind == "merge") side = 0 }
    }
  }' | git fast-import --quiet
  git symbolic-ref HEAD refs/heads/main
  git reset -q --hard
)

# An APFS clone of big with many refs, all made in bulk: 500 local branches feature/bNNNN, 5,000 remote branches
# (origin/feature/bNNNN for the 500 local ones, origin/main, origin/team/rNNNN), 1,500 lightweight tags build-NNNN and
# 500 annotated tags v1.N.N (git fast-import, tagged one minute after the tip), each on a commit spread over
# `git rev-list HEAD`. feature/b0000..b0199 track origin: the even ones in sync, the odd ones a few commits ahead.
many_refs_gen() { # $1 = refs | tags | config; reads .git/many-refs-commits
  MODE="$1" TAGGED="$((T0 + (big + 1) * 60))" python3 - <<'PY'
import os, sys
mode, tagged = os.environ["MODE"], int(os.environ["TAGGED"])
commits = open(".git/many-refs-commits").read().split()
m = len(commits)
def at(i, count, offset=0):
    return commits[min(i * m // count + offset, m - 1)]
out = []
if mode == "refs":
    for i in range(500):
        out.append("create refs/heads/feature/b%04d %s" % (i, at(i, 500)))
        out.append("create refs/remotes/origin/feature/b%04d %s" % (i, at(i, 500, 2 if i < 200 and i % 2 else 0)))
    out.append("create refs/remotes/origin/main %s" % commits[0])
    for i in range(501, 5000):
        out.append("create refs/remotes/origin/team/r%04d %s" % (i, at(i, 5000)))
    for i in range(1500):
        out.append("create refs/tags/build-%04d %s" % (i, at(i, 1500)))
elif mode == "tags":
    for i in range(500):
        name = "v1.%d.%d" % (i // 50, i % 50)
        msg = "Release " + name + "\n"
        out += ["tag " + name, "from " + at(i, 500, 1),
                "tagger Histq Fixture <fixture@histq.invalid> %d +0000" % tagged, "data %d" % len(msg), msg]
else:
    for i in range(200):
        out += ['[branch "feature/b%04d"]' % i, "\tremote = origin", "\tmerge = refs/heads/feature/b%04d" % i]
sys.stdout.write("\n".join(out) + "\n")
PY
}

make_many_refs() (
  mgit() { git -c maintenance.auto=false -c gc.auto=0 "$@"; }
  cp -cR "$root/big" "$root/many-refs"
  cd "$root/many-refs"
  mgit rev-list HEAD > .git/many-refs-commits
  many_refs_gen refs | mgit update-ref --stdin
  many_refs_gen tags | mgit fast-import --quiet
  mgit remote add origin ../many-refs-origin.git
  mgit symbolic-ref refs/remotes/origin/HEAD refs/remotes/origin/main
  many_refs_gen config >> .git/config
  rm .git/many-refs-commits
  mgit pack-refs --all
)

# ---- --perf-extra ----
# The generators are python3 (as scripts/perf-ux-stats.py): ASCII only, index arithmetic, no randomness, so every run
# writes the same bytes and the same commits.

# 5,000 commits on main: commit 1 adds src/OldEngine.swift (20,000 lines), each later one changes 20 lines spread
# over the file; commit 4,000 also renames it to src/Engine.swift (1,000 commits before HEAD).
make_deep_file() (
  git init -q "$root/deep-file"
  cd "$root/deep-file"
  local_config
  T0="$T0" python3 - <<'PY' | git fast-import --quiet
import os, sys
out = sys.stdout.buffer
t0, total, size, rename_at = int(os.environ["T0"]), 5000, 20000, 4000
lines = [b"struct Engine {\n"] + [b"    let v%05d = 0 // initial\n" % i for i in range(1, size - 1)] + [b"}\n"]
path = b"src/OldEngine.swift"
for k in range(1, total + 1):
    if k > 1:
        for j in range(20):
            i = 1 + (k * 7919 + j * 1009) % (size - 2)
            lines[i] = b"    let v%05d = %d // commit %d\n" % (i, k * 31 % 1000, k)
    ts = t0 + k * 60
    msg = b"Engine step %d" % k if k != rename_at else b"Rename OldEngine.swift to Engine.swift"
    out.write(b"commit refs/heads/main\nmark :%d\n" % k)
    out.write(b"author Deep File <deep@histq.invalid> %d +0000\n" % ts)
    out.write(b"committer Deep File <deep@histq.invalid> %d +0000\n" % ts)
    out.write(b"data %d\n%s\n" % (len(msg), msg))
    if k > 1:
        out.write(b"from :%d\n" % (k - 1))
    if k == rename_at:
        out.write(b"R %s src/Engine.swift\n" % path)
        path = b"src/Engine.swift"
    data = b"".join(lines)
    out.write(b"M 644 inline %s\ndata %d\n%s\n" % (path, len(data), data))
PY
  git symbolic-ref HEAD refs/heads/main
  git reset -q --hard
)

# Two commits: Sources/Big.swift (exactly 2,000,000 bytes of Swift, under RepoSession.fileSizeLimit), then one line in
# its middle changed at the same length.
big_swift() { # $1 = 0 | 1 (with the changed line)
  CHANGED="$1" python3 - <<'PY'
import os, sys
size, changed = 2_000_000, os.environ["CHANGED"] == "1"
block = (
    "/// Item %(i)d of the generated catalog.\n"
    "struct Item%(i)d: Hashable, Sendable {\n"
    "    let id: Int = %(i)d\n"
    "    var name: String = \"item-%(i)05d\" // the display name\n"
    "    var price: Double = %(p)d.%(c)02d\n"
    "    /* a block comment\n"
    "       over two lines */\n"
    "    func total(_ count: Int) -> Double {\n"
    "        if count > 0x%(h)X { return price * Double(count) * 0.9 }\n"
    "        return price * Double(count)\n"
    "    }\n"
    "}\n\n"
)
parts, length, i = [], 0, 0
while True:
    text = block % {"i": i, "p": i * 7 % 1000, "c": i % 100, "h": i % 4096}
    if length + len(text) > size - 64:
        break
    parts.append(text)
    length += len(text)
    i += 1
tail = "// end of the generated catalog: %d items\n" % i
parts.append("//" + "-" * (size - length - len(tail) - 3) + "\n" + tail)
text = "".join(parts)
if changed:
    # The middle item's name: "item-<5 digits>" becomes "ITEM-<5 digits>".
    old = '    var name: String = "item-%05d"' % (i // 2)
    assert text.count(old) == 1
    text = text.replace(old, old.replace("item-", "ITEM-"), 1)
data = text.encode("ascii")
assert len(data) == size, len(data)
sys.stdout.buffer.write(data)
PY
}

make_big_file() (
  n=200
  git init -q "$root/big-file"
  cd "$root/big-file"
  local_config
  mkdir -p Sources
  big_swift 0 > Sources/Big.swift
  git add -A
  commit "Add the generated catalog"
  big_swift 1 > Sources/Big.swift
  git add -A
  commit "Rename one item"
)

# main merging feature, stopped with one both-modified file: Sources/Conflict.swift, 25,000 lines (about 1.75 MB),
# each side changing the same 200 lines 125 lines apart (one conflict region each).
conflict_swift() { # $1 = base | main | feature
  SIDE="$1" python3 - <<'PY'
import os, sys
side, lines = os.environ["SIDE"], []
for i in range(25000):
    value = side if side != "base" and i % 125 == 60 else "base"
    lines.append('    static let value%05d = "%s" // line %05d of the conflict fixture\n' % (i, value, i))
sys.stdout.write("".join(lines))
PY
}

make_big_conflict() (
  n=300
  git init -q "$root/big-conflict"
  cd "$root/big-conflict"
  local_config
  mkdir -p Sources
  conflict_swift base > Sources/Conflict.swift
  git add -A
  commit "Base"
  git switch -q -c feature
  conflict_swift feature > Sources/Conflict.swift
  git add -A
  commit "Feature changes"
  git switch -q main
  conflict_swift main > Sources/Conflict.swift
  git add -A
  commit "Main changes"
  tick
  git merge --no-edit feature > /dev/null 2>&1 || true
  [ -f .git/MERGE_HEAD ] || die "big-conflict: merge did not stop"
  [ "$(unmerged_count .)" = 1 ] || die "big-conflict: expected 1 unmerged path"
  [ "$(grep -c '^<<<<<<<' Sources/Conflict.swift)" = 200 ] || die "big-conflict: expected 200 conflict regions"
  [ "$(wc -c < Sources/Conflict.swift)" -lt 2000000 ] || die "big-conflict: file over 2,000,000 bytes"
)

# Two commits: data/long.json, one line of JSON (999,999 bytes and its newline), then one value in its middle changed at
# the same length.
long_json() { # $1 = 0 | 1 (with the changed value)
  CHANGED="$1" python3 - <<'PY'
import json, os, sys
size, changed = 1_000_000, os.environ["CHANGED"] == "1"
item = '{"id":%d,"name":"item-%05d","price":%d.%02d,"tags":["alpha","beta"],"active":%s,"note":null}'
items, length, i = [], len('{"items":[],"pad":""}\n'), 0
while True:
    text = item % (i, i, i * 7 % 1000, i % 100, "true" if i % 2 else "false")
    if length + len(text) + 1 > size - 16:
        break
    items.append(text)
    length += len(text) + 1
    i += 1
if changed:
    middle = len(items) // 2
    items[middle] = items[middle].replace('["alpha"', '["gamma"', 1)
line = '{"items":[' + ",".join(items) + '],"pad":"'
line += "x" * (size - 1 - len(line) - 2) + '"}'
json.loads(line)
data = (line + "\n").encode("ascii")
assert len(data) == size, len(data)
sys.stdout.buffer.write(data)
PY
}

make_long_line() (
  n=400
  git init -q "$root/long-line"
  cd "$root/long-line"
  local_config
  mkdir -p data
  long_json 0 > data/long.json
  git add -A
  commit "Add the long JSON"
  long_json 1 > data/long.json
  git add -A
  commit "Change one tag"
)

# Two commits: a README, then 50,000 small files under pkg00..pkg49/mod00..mod49/file00..file19.txt.
make_many_files() (
  git init -q "$root/many-files"
  cd "$root/many-files"
  local_config
  T0="$T0" python3 - <<'PY' | git fast-import --quiet
import os, sys
out, t0 = sys.stdout.buffer, int(os.environ["T0"])
def head(mark, ts, msg):
    out.write(b"commit refs/heads/main\nmark :%d\n" % mark)
    out.write(b"author Many Files <many@histq.invalid> %d +0000\n" % ts)
    out.write(b"committer Many Files <many@histq.invalid> %d +0000\n" % ts)
    out.write(b"data %d\n%s\n" % (len(msg), msg))
def inline(path, data):
    out.write(b"M 644 inline %s\ndata %d\n%s\n" % (path, len(data), data))
head(1, t0 + 60, b"Add README")
inline(b"README.md", b"# Many files\n")
head(2, t0 + 120, b"Add 50,000 files")
out.write(b"from :1\n")
for a in range(50):
    for b in range(50):
        for c in range(20):
            inline(b"pkg%02d/mod%02d/file%02d.txt" % (a, b, c), b"pkg %02d mod %02d file %02d\n" % (a, b, c))
PY
  git symbolic-ref HEAD refs/heads/main
  git reset -q --hard
)

make_graph
make_conflict
make_conflict_rebase
make_conflict_pr
make_expected
if [ -n "$big" ]; then make_big "$big"; fi
if [ "$many_refs" -eq 1 ]; then make_many_refs; fi
if [ "$perf_extra" -eq 1 ]; then
  make_deep_file
  make_big_file
  make_big_conflict
  make_long_line
  make_many_files
fi
echo "fixtures ready in $root"
