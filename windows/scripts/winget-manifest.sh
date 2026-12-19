#!/usr/bin/env bash
# Renders the three winget manifests of Coprimal.Histq (multi-file, ManifestVersion 1.6.0) for one Windows pack (M13).
#
# Usage: windows/scripts/winget-manifest.sh <version> <assets-dir> <out-dir> [--url-base <url>]
#   <version>     X.Y.Z for a release, 0.0.N-dev for a dev pack. A dev version needs --url-base (exit 1 without it).
#   <assets-dir>  holds each architecture's Setup.exe, looked up in this order:
#                   <assets-dir>/win-<arch>/Histq-win-<arch>-Setup.exe   (the fetch-release.sh layout: release/windows/<version>)
#                   <assets-dir>/Histq-win-<arch>-Setup.exe
#                 for arch x64 and arm64. A missing file is an error: a sha256 is never written for a file that is absent.
#   <out-dir>     created if needed; Coprimal.Histq.yaml, .installer.yaml and .locale.en-US.yaml are written (overwritten) there.
#   --url-base    InstallerUrl base (http or https, no whitespace, quotes or #). Default:
#                 https://github.com/Coprimal/Histq/releases/download/v<version>
#   The sha256 comes from `shasum -a 256` (macOS). ReleaseDate is today in UTC. ProductCode is `Histq`, the name of the
#   HKCU Uninstall key Velopack writes for packId Histq (phase 1 of the M13 plan, task 1.8).
# Exit 0 when the three files are written, 1 on a refused input or a missing asset, 2 on bad usage. Nothing is submitted anywhere.
set -euo pipefail

usage() { echo "usage: winget-manifest.sh <version> <assets-dir> <out-dir> [--url-base <url>]" >&2; exit 2; }

[ $# -eq 3 ] || [ $# -eq 5 ] || usage
VERSION=$1
ASSETS=$2
OUT=$3
URL_BASE=""
if [ $# -eq 5 ]; then
  [ "$4" = "--url-base" ] || usage
  URL_BASE=$5
fi

DEV=0
if [[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  :
elif [[ "$VERSION" =~ ^0\.0\.[0-9]+-dev$ ]]; then
  DEV=1
else
  echo "winget-manifest: version '$VERSION' is neither X.Y.Z nor 0.0.N-dev" >&2
  exit 1
fi

if [ -n "$URL_BASE" ]; then
  if ! [[ "$URL_BASE" =~ ^https?://[^[:space:]\"\'#]+$ ]]; then
    echo "winget-manifest: --url-base must be an http(s) URL without whitespace, quotes or #" >&2
    exit 1
  fi
  URL_BASE=${URL_BASE%/}
elif [ "$DEV" = 1 ]; then
  echo "winget-manifest: a dev version needs --url-base (a dev pack is never on the GitHub release)" >&2
  exit 1
else
  URL_BASE="https://github.com/Coprimal/Histq/releases/download/v$VERSION"
fi

[ -d "$ASSETS" ] || { echo "winget-manifest: $ASSETS is not a directory" >&2; exit 1; }

# Every hash first: a missing asset leaves nothing half-written.
for arch in x64 arm64; do
  name="Histq-win-$arch-Setup.exe"
  if [ -f "$ASSETS/win-$arch/$name" ]; then
    file="$ASSETS/win-$arch/$name"
  elif [ -f "$ASSETS/$name" ]; then
    file="$ASSETS/$name"
  else
    echo "winget-manifest: $name not found in $ASSETS/win-$arch/ or $ASSETS/" >&2
    exit 1
  fi
  sha=$(shasum -a 256 "$file" | awk '{print $1}')
  [[ "$sha" =~ ^[0-9a-f]{64}$ ]] || { echo "winget-manifest: could not hash $file" >&2; exit 1; }
  if [ "$arch" = x64 ]; then SHA_X64=$sha; else SHA_ARM64=$sha; fi
done

DATE=$(date -u +%F)
ID=Coprimal.Histq
SCHEMA=1.6.0
mkdir -p "$OUT"

cat > "$OUT/$ID.yaml" <<YAML
# yaml-language-server: \$schema=https://aka.ms/winget-manifest.version.$SCHEMA.schema.json
PackageIdentifier: $ID
PackageVersion: $VERSION
DefaultLocale: en-US
ManifestType: version
ManifestVersion: $SCHEMA
YAML

cat > "$OUT/$ID.installer.yaml" <<YAML
# yaml-language-server: \$schema=https://aka.ms/winget-manifest.installer.$SCHEMA.schema.json
PackageIdentifier: $ID
PackageVersion: $VERSION
InstallerLocale: en-US
InstallerType: exe
Scope: user
InstallModes:
  - interactive
  - silent
  - silentWithProgress
InstallerSwitches:
  Silent: --silent
  SilentWithProgress: --silent
UpgradeBehavior: install
ProductCode: Histq
ReleaseDate: $DATE
Installers:
  - Architecture: x64
    InstallerUrl: $URL_BASE/Histq-win-x64-Setup.exe
    InstallerSha256: $SHA_X64
  - Architecture: arm64
    InstallerUrl: $URL_BASE/Histq-win-arm64-Setup.exe
    InstallerSha256: $SHA_ARM64
ManifestType: installer
ManifestVersion: $SCHEMA
YAML

cat > "$OUT/$ID.locale.en-US.yaml" <<YAML
# yaml-language-server: \$schema=https://aka.ms/winget-manifest.defaultLocale.$SCHEMA.schema.json
PackageIdentifier: $ID
PackageVersion: $VERSION
PackageLocale: en-US
Publisher: Coprimal
PublisherUrl: https://coprimal.dev
PackageName: Histq
PackageUrl: https://histq.coprimal.dev
License: GPL-3.0
LicenseUrl: https://github.com/Coprimal/Histq/blob/main/LICENSE
ShortDescription: A native git client that drives the git you already have.
Moniker: histq
Tags:
  - git
  - git-client
  - version-control
ManifestType: defaultLocale
ManifestVersion: $SCHEMA
YAML

echo "winget-manifest: wrote $OUT/$ID.yaml, $ID.installer.yaml and $ID.locale.en-US.yaml (version $VERSION)"
