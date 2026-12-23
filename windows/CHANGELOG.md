# Changelog

All notable changes to Histq for Windows are listed here. Windows ships in the same version and the same GitHub release as macOS (see the root [CHANGELOG.md](../CHANGELOG.md) for the macOS notes). `scripts/publish-release.sh --windows` uses the `## [X.Y.Z]` section of the version being released as the Windows part of the GitHub Release notes.

## [Unreleased]

### Changed
- The commit card gives a long message more room, and Show More grows the card over the file list to read more of it.

## [0.9.0] - 2026-12-21

### Added
- The first Windows release: a native WinUI 3 git client for Windows 11 (x64 and ARM64) that drives the Git for Windows you already have, with the same features as the macOS app.
- A per-user installer for each architecture (`Histq-win-arm64-Setup.exe`, `Histq-win-x64-Setup.exe`, built with Velopack), and a portable zip per architecture.
- Updates inside the app: it checks 10 seconds after launch and then once a day, downloads a newer version in the background, and installs it when you quit or from the Update button in the toolbar. Help › Check for Updates checks on demand, and Help › About shows the update status.
- `.histqws` workspace files open in Histq when you double-click them; a second launch with a workspace file or a folder opens it in the running window.
- The Trust Host dialog names the remote it scans (for example "Remote origin") and reads a remote with a port (`ssh://git@host:2222/repo`) as that host and port; with several ssh remotes and no host from ssh it lists them and guesses none.
- The terminal drawer shows "Shell is not reading: input dropped" for a few seconds when the shell does not read its input and the input is refused.
- Secrets in the commit text that Catch Up sends to an AI provider are redacted.
- One streamed AI answer ends after 10 minutes with the usual "timed out" message, keeping the text received so far.
