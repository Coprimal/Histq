#!/usr/bin/env bash
#
# ship.sh - End-to-end local release: build -> sign -> notarize -> GitHub Release -> appcast
#           -> Homebrew cask.
#
# Run this AFTER the version-bump commit (scripts/bump-version.sh + CHANGELOG.md) is pushed
# to main. It chains scripts/build-and-notarize.sh, scripts/publish-release.sh,
# scripts/publish-appcast.sh and scripts/publish-cask.sh with no interactive prompts. Before building it requires: branch
# main, HEAD == origin/main (only pushed commits ship), a clean tree of tracked files, gh
# authenticated, a non-empty `## [X.Y.Z]` CHANGELOG.md section and no existing tag vX.Y.Z (the
# bump check).
#
# With --windows the same release also carries the Windows assets (one shared vX.Y.Z). The Windows
# pack is built BEFORE this script (vm-build.sh -Pack in the Windows VM, then
# windows/scripts/fetch-release.sh <X.Y.Z> -> release/windows/<X.Y.Z>/). --windows requires, before
# the notarization: the pack folder, csproj <Version> == MARKETING_VERSION, a `## [X.Y.Z]` section
# in windows/CHANGELOG.md (as committed), and windows/scripts/check-release.sh passing in release mode on the
# pack with --commit <the release commit>. It then passes --windows on to publish-release.sh.
# Without --windows nothing changes: a Mac-only release as before.
#
# Prereqs (one-time - docs/RELEASING.md section 0, details in each script's header):
#   - "Developer ID Application" cert of team TEAM_ID in the login Keychain
#   - TEAM_ID (default 86H6CNLN4C, or export TEAM_ID=<id>)
#   - notarytool credential profile (default "apple-notary")
#   - Sparkle EdDSA key (generate_keys --account Histq) + SUPublicEDKey in App/Info.plist
#   - Xcode 27+ selected and xcodegen installed
#   - gh CLI authenticated, origin = github.com/<GH_REPO> (default Coprimal/Histq), with push
#     rights on the tap <GH_REPO owner>/homebrew-tap, default Coprimal/homebrew-tap (TAP_REPO)
#
# Usage:
#   scripts/ship.sh
#   scripts/ship.sh --windows                # also publish release/windows/<X.Y.Z>/ (macOS + Windows)
#   NOTARY_PROFILE=my-profile scripts/ship.sh
#   ARCHS="arm64 x86_64" GH_REPO=owner/repo scripts/ship.sh
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

WINDOWS=false
for arg in "$@"; do
  case "$arg" in
    --windows) WINDOWS=true ;;
    *) echo "usage: scripts/ship.sh [--windows]" >&2; exit 1 ;;
  esac
done

GH_REPO="${GH_REPO:-Coprimal/Histq}"
export GH_REPO

BRANCH="$(git rev-parse --abbrev-ref HEAD)"
[[ "$BRANCH" == "main" ]] \
  || { echo "error: releases ship from 'main' (you are on '$BRANCH')." >&2; exit 1; }

# Only what is already on origin/main ships: the release commit is pushed before this runs.
git fetch -q origin main || { echo "error: git fetch origin main failed" >&2; exit 1; }
if [[ "$(git rev-parse HEAD)" != "$(git rev-parse origin/main)" ]]; then
  echo "error: HEAD ($(git rev-parse --short HEAD)) is not origin/main ($(git rev-parse --short origin/main))." >&2
  echo "       push the release commit (or fast-forward to origin/main), then re-run." >&2
  exit 1
fi

gh auth status >/dev/null 2>&1 || { echo "error: gh is not authenticated - run 'gh auth login'." >&2; exit 1; }

# Step 4 (publish-cask.sh) commits to the tap: check push rights now, not after the release is public.
TAP_REPO="${TAP_REPO:-${GH_REPO%%/*}/homebrew-tap}"
export TAP_REPO
[[ "$(gh api "repos/$TAP_REPO" --jq .permissions.push 2>/dev/null)" == "true" ]] \
  || { echo "error: gh has no push rights on the Homebrew tap $TAP_REPO (set TAP_REPO, or use an account that can push)." >&2; exit 1; }

# Tracked files only: untracked files are ignored.
if [[ -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "error: commit or discard changes to tracked files before building a release" >&2
  exit 1
fi
release_sha="$(git rev-parse HEAD)"

# Version from the committed project.yml (tree is clean, so HEAD == working copy).
VERSION="$(git show HEAD:project.yml \
  | sed -nE 's/^[[:space:]]*MARKETING_VERSION:[[:space:]]*"?([0-9]+\.[0-9]+\.[0-9]+)"?.*/\1/p' \
  | head -1)"
[[ -n "$VERSION" ]] || { echo "error: no MARKETING_VERSION found in project.yml" >&2; exit 1; }

# publish-release.sh needs the release notes: check now, not after a notarization. Same
# extraction as publish-release.sh: the lines between `## [X.Y.Z]` and the next `## ` header.
NOTES_BODY="$(awk -v ver="$VERSION" '
  BEGIN { gsub(/\./, "\\.", ver) }
  capture && /^## / { exit }
  $0 ~ ("^## \\[" ver "\\]") { capture=1; next }
  capture { print }
' CHANGELOG.md 2>/dev/null || true)"
[[ -n "$(printf '%s' "$NOTES_BODY" | tr -d '[:space:]')" ]] \
  || { echo "error: no '## [$VERSION]' section with content in CHANGELOG.md - add the release notes first." >&2; exit 1; }

# Bump check - refuse before building: a re-run must never overwrite release/export/ or spend
# a notarization on a version that is already tagged.
TAG="v$VERSION"
if git rev-parse -q --verify "refs/tags/$TAG" >/dev/null \
   || git ls-remote --exit-code --tags origin "refs/tags/$TAG" >/dev/null 2>&1; then
  echo "error: tag $TAG already exists - bump the version (scripts/bump-version.sh), or delete the tag" >&2
  echo "       if that release failed half-way (git push origin :refs/tags/$TAG && git tag -d $TAG)." >&2
  exit 1
fi

# Windows checks (only with --windows), before any notarization: the one shared version, the
# Windows release notes, and the fetched pack of this version built from this very commit.
WIN_DIR="release/windows/$VERSION"
if [[ "$WINDOWS" == true ]]; then
  CSPROJ_VERSIONS="$(git show "$release_sha:windows/src/Histq.App/Histq.App.csproj" \
    | sed -nE 's|^[[:space:]]*<Version>([^<]*)</Version>[[:space:]]*$|\1|p')"
  [[ "$(printf '%s\n' "$CSPROJ_VERSIONS" | grep -c .)" == "1" && "$CSPROJ_VERSIONS" == "$VERSION" ]] \
    || { echo "error: windows/src/Histq.App/Histq.App.csproj <Version> (${CSPROJ_VERSIONS:-none}) must be the single value $VERSION (MARKETING_VERSION) - run scripts/bump-version.sh $VERSION." >&2; exit 1; }

  WIN_NOTES_BODY="$(awk -v ver="$VERSION" '
    BEGIN { gsub(/\./, "\\.", ver) }
    capture && /^## / { exit }
    $0 ~ ("^## \\[" ver "\\]") { capture=1; next }
    capture { print }
  ' <(git show "$release_sha:windows/CHANGELOG.md" 2>/dev/null || true) || true)"
  [[ -n "$(printf '%s' "$WIN_NOTES_BODY" | tr -d '[:space:]')" ]] \
    || { echo "error: no '## [$VERSION]' section with content in the committed windows/CHANGELOG.md - add the Windows release notes first." >&2; exit 1; }

  [[ -d "$WIN_DIR" ]] \
    || { echo "error: Windows pack $WIN_DIR not found - run the Windows build step first:" >&2
         echo "         windows/scripts/vm-build.sh -Pack -Version $VERSION -Arch both, then windows/scripts/fetch-release.sh $VERSION" >&2
         exit 1; }
  windows/scripts/check-release.sh "$WIN_DIR" "$VERSION" --commit "$release_sha" \
    || { echo "error: the Windows pack check failed ($WIN_DIR); nothing was built or published" >&2; exit 1; }
fi

ZIP="release/export/Histq-$VERSION.zip"

echo "========================================"
echo "  Shipping Histq v$VERSION"
echo "========================================"
echo

# Step 1 - Build, sign, notarize, DMG (Keychain prompt -> Always Allow)
echo "==> Step 1/4: build + notarize"
scripts/build-and-notarize.sh

if [[ "$(git rev-parse HEAD)" != "$release_sha" || -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "error: source changed during build; release was not published" >&2
  exit 1
fi

# Step 2 - Tag + GitHub Release (zip + DMG uploaded)
echo "==> Step 2/4: tag + GitHub Release"
if [[ "$WINDOWS" == true ]]; then
  scripts/publish-release.sh --yes --windows "$WIN_DIR" "$ZIP"
else
  scripts/publish-release.sh --yes "$ZIP"
fi

# Step 3 - Generate + commit + push the appcast
echo "==> Step 3/4: appcast"
scripts/publish-appcast.sh "$ZIP"

# Step 4 - Homebrew cask in the tap (re-runnable on its own if it fails)
echo "==> Step 4/4: Homebrew cask"
scripts/publish-cask.sh "$VERSION" \
  || { echo "error: the release and appcast are out, but the cask was not updated." >&2
       echo "       fix the cause, then run: scripts/publish-cask.sh $VERSION" >&2; exit 1; }

echo
echo "========================================"
echo "  Histq v$VERSION shipped!"
echo "  GitHub : https://github.com/$GH_REPO/releases/tag/v$VERSION"
echo "  Appcast: https://histq.coprimal.dev/appcast.xml (served by pages.yml)"
echo "  Brew   : brew install --cask coprimal/tap/histq"
if [[ "$WINDOWS" == true ]]; then
  echo "  Windows assets (win-arm64, win-x64):"
  for f in "$WIN_DIR"/win-*/Histq-*-Setup.exe "$WIN_DIR"/win-*/Histq-*-Portable.zip \
           "$WIN_DIR"/win-*/Histq-*-full.nupkg "$WIN_DIR"/win-*/releases.win-*.json; do
    if [[ -f "$f" ]]; then echo "    $(basename "$f")"; fi
  done
fi
echo "========================================"
