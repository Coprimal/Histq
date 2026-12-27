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

`buildvm.sh` takes the Mac-wide Linux VM lock (`~/.vmpal-locks/linux.lock`), starts the VM and leaves both for the next command. `vmlock.sh release` stops the VMs this session started and deletes the lock; `vmlock.sh status` shows who holds it. Exit code 75 means another session holds the lock: wait and run again. Exit code 76 means a Linux VM runs without a lock: ask its owner.
