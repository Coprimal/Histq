# Changelog

All notable changes to Histq for Windows are listed here. Windows ships in the same version and the same GitHub release as macOS (see the root [CHANGELOG.md](../CHANGELOG.md) for the macOS notes). `scripts/publish-release.sh --windows` uses the `## [X.Y.Z]` section of the version being released as the Windows part of the GitHub Release notes.

## [Unreleased]

### Added
- The first Windows release: a native WinUI 3 git client for Windows 11 (x64 and ARM64) that drives the Git for Windows you already have, with the same features as the macOS app.
- A per-user installer for each architecture (`Histq-win-arm64-Setup.exe`, `Histq-win-x64-Setup.exe`, built with Velopack), and a portable zip per architecture.
- Updates inside the app: it checks 10 seconds after launch and then once a day, downloads a newer version in the background, and installs it when you quit or from the Update button in the toolbar. Help › Check for Updates checks on demand, and Help › About shows the update status.
- `.histqws` workspace files open in Histq when you double-click them; a second launch with a workspace file or a folder opens it in the running window.
