#!/usr/bin/env bash
#
# bump-version.sh - Bump Histq's version for a release.
#
# Edits the two version settings in project.yml (the XcodeGen source of truth; the app uses a
# generated Info.plist, so these build settings are the only place the version lives):
#   MARKETING_VERSION       -> CFBundleShortVersionString (user-facing, the vX.Y.Z tag)
#   CURRENT_PROJECT_VERSION -> CFBundleVersion (build number)
#
# It also keeps the Windows app version in step: when a marketing version is given, the single
# <Version> line of windows/src/Histq.App/Histq.App.csproj is set to the same value (without one
# it is left alone). The csproj must hold exactly one <Version> line, else nothing is written.
#
# The build number ALWAYS increments by 1, so every release has a strictly higher build.
#
# Prereqs: perl (ships with macOS).
#
# Usage:
#   scripts/bump-version.sh 1.1.0     # set marketing version 1.1.0 (project.yml + csproj), build +1
#   scripts/bump-version.sh           # keep marketing version, build +1 only
#   PROJECT_YML=/tmp/p.yml HISTQ_CSPROJ=/tmp/c.csproj scripts/bump-version.sh 1.0.1   # other files (tests)
#
# Review the diff and commit the bump yourself.
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT_YML="${PROJECT_YML:-$REPO_ROOT/project.yml}"
HISTQ_CSPROJ="${HISTQ_CSPROJ:-$REPO_ROOT/windows/src/Histq.App/Histq.App.csproj}"
NEW_MARKETING="${1:-}"

[[ -f "$PROJECT_YML" ]] || { echo "error: $PROJECT_YML not found" >&2; exit 1; }

if [[ -n "$NEW_MARKETING" && ! "$NEW_MARKETING" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "error: marketing version must look like 1.2.3 (got \"$NEW_MARKETING\")" >&2
  exit 1
fi

CURRENT_BUILD="$(grep -Eo 'CURRENT_PROJECT_VERSION: *"?[0-9]+' "$PROJECT_YML" | grep -Eo '[0-9]+$' | head -1 || true)"
[[ -n "$CURRENT_BUILD" ]] || { echo "error: no CURRENT_PROJECT_VERSION found in $PROJECT_YML" >&2; exit 1; }
NEXT_BUILD=$((CURRENT_BUILD + 1))

# Only when a marketing version is given: check the csproj before editing anything (exactly one
# <Version> line, or refuse). A build-only bump does not touch it and works without it.
if [[ -n "$NEW_MARKETING" ]]; then
  [[ -f "$HISTQ_CSPROJ" ]] || { echo "error: $HISTQ_CSPROJ not found" >&2; exit 1; }
  CSPROJ_VERSION_LINES="$(grep -cE '^[[:space:]]*<Version>[^<]*</Version>[[:space:]]*$' "$HISTQ_CSPROJ" || true)"
  if [[ "$CSPROJ_VERSION_LINES" != "1" ]]; then
    echo "error: $HISTQ_CSPROJ must hold exactly one <Version> line (found $CSPROJ_VERSION_LINES); nothing was changed" >&2
    exit 1
  fi
fi

perl -i -pe "s/(CURRENT_PROJECT_VERSION: *)\"?[0-9]+\"?/\${1}${NEXT_BUILD}/" "$PROJECT_YML"
if [[ -n "$NEW_MARKETING" ]]; then
  perl -i -pe "s/(MARKETING_VERSION: *)\"?[0-9.]+\"?/\${1}${NEW_MARKETING}/" "$PROJECT_YML"
  perl -i -pe "s{(^\\s*<Version>)[^<]*(</Version>)}{\${1}${NEW_MARKETING}\${2}}" "$HISTQ_CSPROJ"
fi

echo "==> Build number (CFBundleVersion):  ${CURRENT_BUILD} -> ${NEXT_BUILD}"
if [[ -n "$NEW_MARKETING" ]]; then
  echo "==> Marketing version:               set to ${NEW_MARKETING} (project.yml and the Windows csproj)"
else
  echo "==> Marketing version:               unchanged"
fi
grep -nE 'MARKETING_VERSION|CURRENT_PROJECT_VERSION' "$PROJECT_YML"
if [[ -n "$NEW_MARKETING" ]]; then grep -nE '^[[:space:]]*<Version>' "$HISTQ_CSPROJ"; fi
