<div align="center">

<img src="assets/logo_512.png" width="128" alt="Histq icon">

# Histq

**A native git client for macOS and Windows that drives the git you already have.**

[![Latest release](https://img.shields.io/github/v/release/Coprimal/Histq)](https://github.com/Coprimal/Histq/releases/latest)
[![License: GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-blue)](LICENSE)
![macOS 15+](https://img.shields.io/badge/macOS-15%2B-blue)
![Windows 11](https://img.shields.io/badge/Windows-11-blue)

[Website](https://histq.coprimal.dev) · [Docs](https://histq.coprimal.dev/docs.html) · [Download](https://github.com/Coprimal/Histq/releases/latest) · [Changelog](CHANGELOG.md)

<img src="assets/screenshot.png" alt="Histq window: commit graph, branch, remote and worktree sidebar, and the selected commit's details and changed files">

</div>

Histq is written in SwiftUI and AppKit on macOS, and in C# and WinUI 3 on Windows. It runs the `git` you already have,
so your repositories, config, SSH keys and hooks work as they are.

- Fast commit graph with search
- Stage files, hunks or lines; a line-by-line conflict editor
- Edit a working-tree text file in place (Cmd-S or Ctrl+S saves it, line endings kept)
- Interactive rebase, merge (fast-forward only or always a merge commit), and undo/redo for local operations
- Patch files: copy or save commits, uncommitted changes or a file as a patch, and apply one from a file or the clipboard
- Worktrees, tabs and a command palette (Cmd-K or Ctrl+K)
- Submodules: status in the sidebar, init, update, add, remove, and an automatic update after checkout, pull, merge and rebase
- Per-tab profiles: identity, commit signing, SSH key, GitHub account
- GitHub pull requests and issues
- Optional AI help with your own provider key; a `.aiignore` file (gitignore-style patterns: `#` comments, `*`, `?`, `**`, `[...]`, `\` escapes, a leading or trailing `/`; case-insensitive; no `!` lines) keeps files out of it; Settings › AI can hide every AI button
- A terminal drawer per tab

More in the [docs](https://histq.coprimal.dev/docs.html).

## Install

Download the `.dmg` from [Releases](https://github.com/Coprimal/Histq/releases/latest) and drag Histq to
`/Applications`, or install it with [Homebrew](https://brew.sh):

```sh
brew install --cask coprimal/tap/histq
```

It updates itself with [Sparkle](https://sparkle-project.org).

Needs macOS 15 or later on Apple silicon, and git 2.36 or later (the Command Line Tools git or Homebrew's).

## Install on Windows

Histq also runs on Windows 11 (x64 and ARM64). It uses the [Git for Windows](https://gitforwindows.org) you already have.

- Download `Histq-win-arm64-Setup.exe` (Windows on ARM) or `Histq-win-x64-Setup.exe` (Intel and AMD PCs) from
  [Releases](https://github.com/Coprimal/Histq/releases/latest) and run it. It installs per user, with no administrator prompt.
- The build is unsigned for now, so SmartScreen may show "Windows protected your PC": click "More info", then "Run anyway".
- Prefer no installer? `Histq-win-<arch>-Portable.zip` holds the same app: unzip it anywhere and run `Histq.exe`. A portable copy does not update itself.
- An installed copy updates itself: it checks 10 seconds after launch and then once a day, and installs a newer version when you quit or from the Update button.
- To uninstall, use Settings > Apps > Installed apps > Histq. Your settings stay in `%APPDATA%\Histq`.

## Privacy

No account, no analytics, no telemetry. Histq goes online only for your git remotes, GitHub once you connect an
account, an AI provider when you click an AI button, real avatars if you turn them on, and update checks. Details on
the [privacy page](https://histq.coprimal.dev/privacy.html).

## Development

The app links a Rust core that is not in git as a built library. Building it needs rustup and a `.cargo/config.toml`:
see [Setup](CONTRIBUTING.md#setup).

```sh
brew install xcodegen
scripts/build-core.sh --apple
xcodegen generate
xcodebuild -project Histq.xcodeproj -scheme Histq -configuration Debug -skipPackagePluginValidation build
```

See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

© 2026 Coprimal. [GPL-3.0](LICENSE).

## More apps from Coprimal

[FlyPad](https://flypad.coprimal.dev) · [Dblore](https://dblore.coprimal.dev) · [Dotlore](https://dotlore.coprimal.dev) · [EchoDiar](https://echodiar.coprimal.dev) · [PopGuy](https://popguy.coprimal.dev) · [Memlore](https://memlore.app) · [Xpense](https://xpense.coprimal.dev) · [LocalChat](https://localchat.coprimal.dev) · [Coding Friend](https://cf.coprimal.dev) · [face-grouper](https://github.com/Coprimal/face-grouper) · [CmdTab](https://github.com/Coprimal/CmdTab) · [SimpleMapper](https://github.com/Coprimal/SimpleMapper) · [OpenDisplay](https://github.com/Coprimal/OpenDisplay) · [FastMoji](https://github.com/Coprimal/FastMoji) · [SegDown](https://github.com/Coprimal/SegDown) · [Quick Clear](https://github.com/Coprimal/quick-clear-chrome)
