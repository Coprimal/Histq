#!/usr/bin/env bash
#
# publish-release.sh - Tag + publish a Histq GitHub Release.
#
# Runs after scripts/build-and-notarize.sh, once the notarized + stapled .zip exists.
# Ties four things to ONE source of truth so they can never drift:
#   - version : MARKETING_VERSION in the COMMITTED project.yml at HEAD (= the app's
#               CFBundleShortVersionString, so the tag always matches the app)
#   - tag     : vX.Y.Z, created at HEAD and pushed
#   - notes   : the `## [X.Y.Z]` section of CHANGELOG.md, written to a sibling
#               Histq-X.Y.Z.md next to the zip and used as the release body
#   - release : `gh release create` with that tag, the zip asset, and the notes;
#               the sibling .dmg (manual-download asset) is uploaded when present
#
# With --windows <dir> the same release also carries the Windows assets (one shared vX.Y.Z):
#   - <dir> is the fetched pack folder (release/windows/<X.Y.Z>, see windows/scripts/fetch-release.sh)
#     holding win-arm64/, win-x64/ and build-info.json
#   - before anything is published, windows/scripts/check-release.sh runs in release mode against
#     the pack with --commit HEAD; windows/CHANGELOG.md (as committed at HEAD) must have a `## [X.Y.Z]` section
#   - the body is "## macOS" (CHANGELOG.md notes), "## Windows" (windows/CHANGELOG.md notes) and
#     "## Installing on Windows" (windows/scripts/install-notes.md)
#   - the release is created as a DRAFT, every asset is uploaded, and only then is it published
#     (`gh release edit --draft=false`), so the Velopack feed never sees a partial release
#
# This does NOT build/sign/notarize (build-and-notarize.sh) or commit anything. It only
# creates + pushes the tag and the GitHub Release. scripts/ship.sh runs the whole chain.
#
# Prereqs:
#   - gh CLI installed and authenticated (gh auth login)
#   - origin = github.com/<GH_REPO> (default Coprimal/Histq), release commit pushed to origin/main
#   - CHANGELOG.md at the repo root with a `## [X.Y.Z] - <date>` section for this version
#     (the scaffold ships one with a 0.1.0 section; fill in its date)
#
# Usage:
#   scripts/publish-release.sh                    # zip = release/export/Histq-<HEAD version>.zip
#   scripts/publish-release.sh release/export/Histq-1.0.0.zip
#   scripts/publish-release.sh --yes [<zip>]      # no prompt
#   scripts/publish-release.sh --windows release/windows/1.0.0 [<zip>]   # macOS + Windows assets
#   scripts/publish-release.sh --dry-run [--windows <dir>] [<zip>]       # print every write, run none
#   GH_REPO=owner/repo scripts/publish-release.sh # another GitHub repo
#
# --dry-run runs every check but writes nothing (no tag, push, release, upload or notes file): each
# write is printed as "DRY-RUN: <command>". These checks print "WARN:" instead of failing (a real
# run fails on each): not on main, origin mismatch, HEAD not on origin/main (or a failing fetch),
# tag exists, the pack's build-info commit differs from HEAD, no `## [X.Y.Z]` in windows/CHANGELOG.md,
# gh not authenticated, zip missing (the zip argument may be absent). Exit 0 when only WARNs occurred.
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHANGELOG="$REPO_ROOT/CHANGELOG.md"
INSTALL_NOTES="$REPO_ROOT/windows/scripts/install-notes.md"
CHECK_RELEASE="$REPO_ROOT/windows/scripts/check-release.sh"
GH_REPO="${GH_REPO:-Coprimal/Histq}"

usage() {
  echo "usage: scripts/publish-release.sh [--yes|-y] [--dry-run] [--windows <pack-dir>] [<notarized-zip>]" >&2
  exit 1
}

# --- 0. Args & tools -------------------------------------------------------
YES=false
DRY_RUN=false
WINDOWS_DIR=""
ZIP=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --yes|-y) YES=true ;;
    --dry-run) DRY_RUN=true ;;
    --windows)
      [[ $# -ge 2 && "$2" != -* ]] || usage
      WINDOWS_DIR="$2"; shift ;;
    -*) usage ;;
    *) ZIP="$1" ;;
  esac
  shift
done

# The one path for every write (tag, push, release create/upload/edit, notes file): a dry run prints
# the command instead of running it. Nothing else in this script writes.
write() {
  if [[ "$DRY_RUN" == true ]]; then
    echo "DRY-RUN: $*"
  else
    "$@"
  fi
}

# A check that a dry run may only WARN about: a real run fails on it. Extra args are hint lines.
WARNINGS=0
soft_fail() {
  local msg="$1"; shift
  if [[ "$DRY_RUN" == true ]]; then
    echo "WARN: $msg" >&2
    local hint; for hint in "$@"; do echo "      $hint" >&2; done
    WARNINGS=$((WARNINGS + 1))
  else
    echo "error: $msg" >&2
    local hint; for hint in "$@"; do echo "       $hint" >&2; done
    exit 1
  fi
}

if [[ -n "$ZIP" && -f "$ZIP" ]]; then
  # Resolve the zip before cd so a path relative to the caller's directory still works.
  ZIP="$(cd "$(dirname "$ZIP")" && pwd)/$(basename "$ZIP")"
elif [[ -n "$ZIP" ]]; then
  soft_fail "zip not found: $ZIP"
fi

if [[ -n "$WINDOWS_DIR" ]]; then
  [[ -d "$WINDOWS_DIR" ]] || { echo "error: Windows pack folder not found: $WINDOWS_DIR" >&2; exit 1; }
  WINDOWS_DIR="$(cd "$WINDOWS_DIR" && pwd)"
  [[ "$WINDOWS_DIR" != *"#"* ]] || { echo "error: the Windows pack path must not contain '#' (gh reads path#label as a label): $WINDOWS_DIR" >&2; exit 1; }
  [[ -f "$INSTALL_NOTES" ]] || { echo "error: $INSTALL_NOTES not found" >&2; exit 1; }
  [[ -x "$CHECK_RELEASE" ]] || { echo "error: $CHECK_RELEASE not found or not executable" >&2; exit 1; }
fi

cd "$REPO_ROOT"

[[ -f "$CHANGELOG" ]] \
  || { echo "error: $CHANGELOG not found - create it with a '## [X.Y.Z] - <date>' section per release" >&2; exit 1; }
command -v gh  >/dev/null || { echo "error: gh CLI not installed (https://cli.github.com)" >&2; exit 1; }
command -v git >/dev/null || { echo "error: git not installed" >&2; exit 1; }

# --- 1. Derive the version from the committed project.yml -------------------
# Read HEAD (the tag is created at HEAD), so an uncommitted bump yields a stale VERSION
# here and then trips the zip-name check below. Accepts quoted or bare values.
VERSION="$(git show HEAD:project.yml \
  | sed -nE 's/^[[:space:]]*MARKETING_VERSION:[[:space:]]*"?([0-9]+\.[0-9]+\.[0-9]+)"?.*/\1/p' \
  | sort -u)"
if [[ -z "$VERSION" ]]; then
  echo "error: no MARKETING_VERSION found in HEAD:project.yml" >&2; exit 1
fi
if [[ "$(printf '%s\n' "$VERSION" | wc -l | tr -d ' ')" != "1" ]]; then
  echo "error: MARKETING_VERSION is ambiguous in HEAD:project.yml:" >&2
  printf '  %s\n' $VERSION >&2
  exit 1
fi
TAG="v$VERSION"

if [[ -z "$ZIP" ]]; then
  ZIP="$REPO_ROOT/release/export/Histq-$VERSION.zip"
  [[ -f "$ZIP" ]] || soft_fail "zip not found: $ZIP (run scripts/build-and-notarize.sh first)"
fi

# --- 2. Zip filename must match the version --------------------------------
ZIP_BASE="$(basename "$ZIP")"
if [[ "$ZIP_BASE" != "Histq-$VERSION.zip" ]]; then
  echo "error: zip name \"$ZIP_BASE\" does not match \"Histq-$VERSION.zip\" (version from HEAD)." >&2
  echo "       did you forget to commit the version bump, or pass the wrong zip?" >&2
  exit 1
fi
# The zip must be the notarized + stapled build of this version (stops otherwise). A dry run
# without the zip has already warned above; the check needs the file.
if [[ -f "$ZIP" ]]; then
  "$REPO_ROOT/scripts/check-release-zip.sh" "$ZIP" "$VERSION"
fi

# --- 3. Extract the CHANGELOG section for this version ----------------------
# Capture lines between `## [X.Y.Z]` and the next `## ` header, then trim leading
# and trailing blank lines in the END block (portable to BSD/macOS awk).
extract_notes() {
  awk -v ver="$VERSION" '
    BEGIN { gsub(/\./, "\\.", ver) }          # escape dots so 1.0.0 is literal, not wildcard
    capture && /^## / { exit }                # stop at the next section (or a duplicate header)
    $0 ~ ("^## \\[" ver "\\]") { capture=1; next }
    capture { buf[n++]=$0 }
    END {
      start=0;   while (start < n   && buf[start] ~ /^[[:space:]]*$/) start++
      end=n-1;   while (end >= start && buf[end]  ~ /^[[:space:]]*$/) end--
      for (i = start; i <= end; i++) print buf[i]
    }
  ' "$1"
}

NOTES_BODY="$(extract_notes "$CHANGELOG")"
if [[ -z "$(printf '%s' "$NOTES_BODY" | tr -d '[:space:]')" ]]; then
  echo "error: no '## [$VERSION] - <date>' section with content found in CHANGELOG.md." >&2
  echo "       add the release notes for $VERSION before publishing." >&2
  exit 1
fi

RELEASE_BODY="$NOTES_BODY"
WIN_ASSETS=()
if [[ -n "$WINDOWS_DIR" ]]; then
  WIN_NOTES=""
  # Read from the release commit (HEAD), never the working copy: no uncommitted or untracked notes ship.
  # A file that is not in HEAD gives empty notes, the same as a missing section.
  WIN_NOTES="$(extract_notes <(git show HEAD:windows/CHANGELOG.md 2>/dev/null || true))"
  if [[ -z "$(printf '%s' "$WIN_NOTES" | tr -d '[:space:]')" ]]; then
    soft_fail "no '## [$VERSION]' section with content found in HEAD:windows/CHANGELOG.md." \
      "add the Windows release notes for $VERSION before publishing."
    WIN_NOTES="(no Windows notes for $VERSION yet)"
  fi

  # The pack check, in release mode. A real run checks the commit against HEAD. A dry run checks
  # it against the commit the pack itself records in build-info.json, and reports a difference with
  # HEAD as a WARN: the structural checks (assets, feeds, QA types, override string, clean flag)
  # still run in full and still fail the dry run, so no other failure can pass as a commit WARN.
  # (If build-info.json has no readable commit, HEAD is used and the check fails as in a real run.)
  HEAD_SHA="$(git rev-parse HEAD)"
  CHECK_COMMIT="$HEAD_SHA"
  if [[ "$DRY_RUN" == true ]]; then
    PACK_COMMIT="$(python3 -I -c '
import json, sys
try:
    with open(sys.argv[1], encoding="utf-8-sig") as f:
        c = json.load(f).get("commit")
    print(c if isinstance(c, str) else "")
except Exception:
    print("")
' "$WINDOWS_DIR/build-info.json")"
    if [[ -n "$PACK_COMMIT" ]]; then
      CHECK_COMMIT="$PACK_COMMIT"
      [[ "$PACK_COMMIT" == "$HEAD_SHA" ]] \
        || soft_fail "the Windows pack was built from ${PACK_COMMIT:0:12}, HEAD is ${HEAD_SHA:0:12}." \
             "a real run fails here: rebuild the pack on HEAD."
    fi
  fi
  "$CHECK_RELEASE" "$WINDOWS_DIR" "$VERSION" --commit "$CHECK_COMMIT" \
    || { echo "error: the Windows pack check failed ($WINDOWS_DIR)" >&2; exit 1; }

  for arch in arm64 x64; do
    d="$WINDOWS_DIR/win-$arch"
    # Required: a missing file means a structurally wrong pack, an error even in a dry run.
    for f in "Histq-win-$arch-Setup.exe" "Histq-$VERSION-win-$arch-full.nupkg" \
             "Histq-win-$arch-Portable.zip" "releases.win-$arch.json"; do
      [[ -f "$d/$f" ]] || { echo "error: required Windows asset missing: $d/$f" >&2; exit 1; }
      WIN_ASSETS+=("$d/$f")
    done
    # Optional, uploaded when the pack has them.
    for f in "RELEASES-win-$arch" "assets.win-$arch.json"; do
      if [[ -f "$d/$f" ]]; then WIN_ASSETS+=("$d/$f"); fi
    done
  done
  [[ ${#WIN_ASSETS[@]} -ge 8 ]] || { echo "error: only ${#WIN_ASSETS[@]} Windows assets found, expected at least 8" >&2; exit 1; }

  INSTALL_BODY="$(sed '1{/^# /d;}' "$INSTALL_NOTES" | awk 'NF || started { started=1; print }')"
  RELEASE_BODY="$(printf '## macOS\n\n%s\n\n## Windows\n\n%s\n\n## Installing on Windows\n\n%s' \
    "$NOTES_BODY" "$WIN_NOTES" "$INSTALL_BODY")"
fi

# Path fixed here (for the confirmation echo); written only after the confirm below
# so an aborted run leaves no stray file behind.
NOTES_FILE="$(dirname "$ZIP")/Histq-${VERSION}.md"

# --- 4. Pre-flight checks --------------------------------------------------
BRANCH="$(git rev-parse --abbrev-ref HEAD)"
if [[ "$BRANCH" != "main" ]]; then
  soft_fail "releases must be tagged from 'main' (you are on '$BRANCH')." \
    "merge your release commit to main, check it out, then re-run."
fi

gh auth status >/dev/null 2>&1 || soft_fail "gh is not authenticated - run 'gh auth login'."

# The tag is pushed to origin: origin must be this repo, and HEAD must already be on origin/main.
# "$GH_REPO" is quoted inside the regex so its dots match literally.
ORIGIN_URL="$(git remote get-url origin 2>/dev/null || true)"
[[ "$ORIGIN_URL" =~ ^(https://github\.com/|git@github\.com:|ssh://git@github\.com/)"$GH_REPO"(\.git)?/?$ ]] \
  || soft_fail "origin is '${ORIGIN_URL:-unset}', expected github.com/$GH_REPO (or set GH_REPO=owner/repo)."
git fetch -q origin main \
  || soft_fail "git fetch origin main failed"
git merge-base --is-ancestor HEAD origin/main \
  || soft_fail "HEAD $(git rev-parse --short HEAD) is not on origin/main - push the release commit first."

if git rev-parse -q --verify "refs/tags/$TAG" >/dev/null; then
  soft_fail "tag $TAG already exists locally. Delete it (git tag -d $TAG) or bump the version."
fi
if git ls-remote --exit-code --tags origin "$TAG" >/dev/null 2>&1; then
  soft_fail "tag $TAG already exists on origin. Bump the version (scripts/bump-version.sh)."
fi
if [[ -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "warning: tracked files have uncommitted changes - the tag will point at HEAD, not your working copy." >&2
fi

# --- 5. Confirm ------------------------------------------------------------
echo "About to publish:"
echo "  version : $VERSION"
echo "  tag     : $TAG  (at $(git rev-parse --short HEAD) on branch $BRANCH)"
echo "  repo    : $GH_REPO"
echo "  zip     : $ZIP"
echo "  notes   : $NOTES_FILE"
if [[ -n "$WINDOWS_DIR" ]]; then
  echo "  windows : $WINDOWS_DIR (${#WIN_ASSETS[@]} assets, published as a draft first)"
fi
echo
if [[ "$DRY_RUN" == true ]]; then
  echo "---- release body ----"
  printf '%s\n' "$RELEASE_BODY"
  echo "---- assets ----"
  echo "  $ZIP"
  [[ ! -f "$(dirname "$ZIP")/Histq-${VERSION}.dmg" ]] || echo "  $(dirname "$ZIP")/Histq-${VERSION}.dmg"
  for a in ${WIN_ASSETS[@]+"${WIN_ASSETS[@]}"}; do echo "  $a"; done
  echo "----------------------"
elif [[ "$YES" == false ]]; then
  read -r -p "Proceed? [y/N] " reply
  [[ "$reply" =~ ^[Yy]$ ]] || { echo "aborted."; exit 1; }
fi

# --- 6. Tag + GitHub Release -----------------------------------------------
write_notes_file() { printf '%s\n' "$RELEASE_BODY" > "$1"; }
write write_notes_file "$NOTES_FILE"

echo "==> Tagging $TAG"
write git tag -a "$TAG" -m "Histq $VERSION"
write git push origin "$TAG"

# With --windows the release stays a draft until every asset is uploaded.
CREATE_ARGS=(gh release create "$TAG" "$ZIP" --repo "$GH_REPO" --title "Histq $VERSION" --notes-file "$NOTES_FILE")
[[ -n "$WINDOWS_DIR" ]] && CREATE_ARGS+=(--draft)

echo "==> Creating GitHub Release $TAG"
if ! write "${CREATE_ARGS[@]}"; then
  echo "error: gh release create failed. The tag $TAG was already pushed." >&2
  echo "       fix the issue, then re-run gh release create, or delete the tag:" >&2
  echo "         git push origin :refs/tags/$TAG && git tag -d $TAG" >&2
  exit 1
fi

if [[ -n "$WINDOWS_DIR" ]]; then
  echo "==> Uploading ${#WIN_ASSETS[@]} Windows assets"
  if ! write gh release upload "$TAG" "${WIN_ASSETS[@]}" --repo "$GH_REPO"; then
    echo "error: the Windows upload failed. $TAG is still a DRAFT (nothing is public)." >&2
    echo "       re-run: gh release upload \"$TAG\" <assets> --repo $GH_REPO --clobber, then" >&2
    echo "       gh release edit \"$TAG\" --draft=false --repo $GH_REPO" >&2
    exit 1
  fi
fi

# Upload the DMG as the manual-download asset if it exists next to the zip.
# A raw .zip can break when extracted with third-party unarchivers (._* files pollute
# the bundle's code seal -> Gatekeeper warning); the DMG is always drag-to-install.
DMG="$(dirname "$ZIP")/Histq-${VERSION}.dmg"
if [[ -f "$DMG" ]]; then
  [[ "$DMG" != *"#"* ]] || { echo "error: the DMG path must not contain '#' (gh reads path#label as a label): $DMG" >&2; exit 1; }
  echo "==> Uploading DMG: $DMG"
  if ! write gh release upload "$TAG" "$DMG" --repo "$GH_REPO"; then
    echo "error: the DMG upload failed." >&2
    if [[ -n "$WINDOWS_DIR" ]]; then
      echo "       $TAG is still a DRAFT. Upload it by hand, then publish:" >&2
      echo "         gh release upload \"$TAG\" \"$DMG\" --repo $GH_REPO && gh release edit \"$TAG\" --draft=false --repo $GH_REPO" >&2
    else
      echo "       upload it by hand: gh release upload \"$TAG\" \"$DMG\" --repo $GH_REPO" >&2
    fi
    exit 1
  fi
else
  echo "warning: DMG not found at $DMG - attach it manually:" >&2
  echo "         gh release upload \"$TAG\" <path-to-dmg> --repo $GH_REPO" >&2
fi

if [[ -n "$WINDOWS_DIR" ]]; then
  echo "==> Publishing the draft $TAG"
  if ! write gh release edit "$TAG" --draft=false --repo "$GH_REPO"; then
    echo "error: publishing the draft failed; every asset is uploaded and $TAG is still a DRAFT." >&2
    echo "       publish it by hand: gh release edit \"$TAG\" --draft=false --repo $GH_REPO" >&2
    exit 1
  fi
fi

echo
if [[ "$DRY_RUN" == true ]]; then
  echo "Dry run done: $WARNINGS warning(s), nothing was written."
else
  echo "Done. Published $TAG -> https://github.com/$GH_REPO/releases/tag/$TAG"
fi
