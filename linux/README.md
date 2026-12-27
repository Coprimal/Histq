# Histq for Linux

A Rust app with GTK 4 and libadwaita on top of [`core/histq-core`](../core/histq-core). For now it is a trial that measures whether GTK is fast enough for the graph; it is not a released app.

`linux/` does not compile on the Mac. It is built and tested in the shared Linux build VMs (one for arm64, one for amd64, both Ubuntu 22.04), and the built app is looked at in a Linux test VM.

## Build environment

- The app targets Ubuntu 24.04 (GTK 4.14, libadwaita 1.5, WebKitGTK 6.0, VTE). The build image has no such GTK, so `linux/` is compiled against an Ubuntu 24.04 rootfs used as a sysroot.
- The app's tests run inside that rootfs with `chroot`. It has no `/proc`, no display, no git and no copy of the sources, so a test that needs one of them can't run there (`include_str!` works). Doctests don't run.
- The root workspace (`core/`) needs no GTK: its tests run on the image itself.
- Everything is below `/build/Histq` in the VM: `rootfs/` (owned by root), `rustup/`, `cargo/`, `src/` (a copy of the checkout) and `target/`.
- The VM ids come from `/Volumes/Thi2TB/vmpal-build/linux-vms.conf`, which is not in git. Logs go to `/Volumes/Thi2TB/vmpal-build/Histq/logs`, the programs of the last passed gate to `/Volumes/Thi2TB/vmpal-build/Histq/out/<arch>`.

## Commands

```sh
export HISTQ_SESSION=<session name>
linux/scripts/buildvm.sh arm64 setup      # once per VM; safe to repeat
linux/scripts/buildvm.sh arm64 core-test  # the tests of core/ on Linux
linux/scripts/buildvm.sh arm64 gate       # clippy, tests, release build and library check of linux/
linux/scripts/buildvm.sh arm64 clean      # delete the build output
linux/scripts/vmlock.sh release           # always, also after a failure
```

`sync` alone only copies the sources; `core-test` and `gate` do it themselves. Use `amd64` for the other VM.

`buildvm.sh` and `gate.sh` take the Mac-wide Linux VM lock (`~/.vmpal-locks/linux.lock`), start the VM and leave both for the next command. `vmlock.sh release` stops the VMs this session started and deletes the lock; `vmlock.sh status` shows who holds it. Exit code 75 means another session holds the lock: wait and run again. Exit code 76 means a Linux VM runs without a lock: ask its owner.

## The UI gate

`gate.sh` runs the app of the last `buildvm.sh arm64 gate` in a Linux test VM: `test` (Wayland) or `test-x11`. It judges the numbers with [`gate/thresholds.json`](gate/thresholds.json).

```sh
linux/scripts/gate.sh test limits                       # every row with its limit; touches no VM
linux/scripts/gate.sh test packages                     # the runtime packages the VM lacks; installs nothing
linux/scripts/gate.sh test deploy <repo>                # copies the app and a repo with 1,000,000 commits
linux/scripts/gate.sh test run <name>                   # every row, but for the clicks on the page
linux/scripts/gate.sh test show 60 page --guards none   # opens one view for 60 s
linux/scripts/gate.sh test remove                       # deletes the copies
```

- Views: `graph`, `page`, `terminal` and `control`, a window that only changes its colour. The control runs right before each graph run: when it misses the limits, the VM is the problem and the run does not count.
- Nothing else may run on the Mac during `run`.
- `page` loads [`gate/page.html`](gate/page.html), which tries to run a script and to reach a listener inside the app. The app prints `page connected` for every connection and `page hit <what>` for every request that gets through. `--guards none` proves that each attempt works; with `all` and `no-policy` nothing may get through. Those two also have a proxy that refuses every connection, so `no-policy-no-proxy` shows what the filter and the navigation policy do alone: no request gets through, but a click opens an empty connection. `run` judges what the page does by itself; the links and the form need real clicks in the VM.
- On Ubuntu 24.04 WebKit can't make its sandbox, and aborts the app, unless an AppArmor profile lets the program create user namespaces. `test-x11` therefore needs a profile like Ubuntu's own `/etc/apparmor.d/epiphany` for `~/Downloads/histq-gate/histq`. The package of the real app has to install one.
- GNOME may lock the screen as soon as `run` ends and gives the idle delay back: unlock it before the next run.
- Results are in `/Volumes/Thi2TB/vmpal-build/Histq/gate/<vm>/<name>/`.
