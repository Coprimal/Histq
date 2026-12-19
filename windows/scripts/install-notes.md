# Installing Histq on Windows

The Windows build is unsigned for now.

- **Install:** run `Histq-win-<arch>-Setup.exe` (`arm64` for Windows on ARM, `x64` for Intel and AMD PCs). It installs
  per user, under `%LOCALAPPDATA%\Histq`, and shows no administrator (UAC) prompt: the app imports no Visual C++
  runtime (the P0a import scan of its native DLLs found none), so nothing is installed machine-wide.
- **SmartScreen:** because the build is unsigned, Windows may show "Windows protected your PC". Click "More info",
  then "Run anyway".
- **Portable zip:** `Histq-win-<arch>-Portable.zip` holds the same app. Unzip it anywhere and run `Histq.exe`. A
  portable copy does not update itself.
- **Uninstall:** Settings > Apps > Installed apps > Histq > Uninstall. It removes the app and its per-user registry
  keys; your settings and repositories' data stay in `%APPDATA%\Histq`.
- **Updates:** an installed copy checks for a newer release 10 seconds after launch, then once a day. A newer version
  downloads in the background; it installs when you quit Histq, or at once from the Update button in the toolbar.
