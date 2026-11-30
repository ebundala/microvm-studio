<p align="center">
  <img src="packaging/icons/microvm-studio-128.png" width="96" alt="MicroVM Studio logo">
</p>

<h1 align="center">MicroVM Studio</h1>

<p align="center">
  A Linux desktop app for running <a href="https://firecracker-microvm.github.io/">Firecracker</a> microVMs on your own machine:
  get an image, create a VM, open a terminal in it, and reach its web services on localhost.
</p>

<p align="center">
  <a href="https://ebundala.github.io/microvm-studio/"><b>Website</b></a> ·
  <a href="https://github.com/ebundala/microvm-studio/releases/latest"><b>Download</b></a> ·
  <a href="https://github.com/ebundala/microvm-studio/issues">Report a problem</a>
</p>

![Virtual machines page with a VM's details open](docs/screenshots/vms-dark.png)

## Install

Download from the [latest release](https://github.com/ebundala/microvm-studio/releases/latest).
All builds are self-contained 64-bit Linux binaries: .NET does not need to be installed, and
Firecracker and jailer are included.

| Format | How |
|---|---|
| **Debian / Ubuntu** `.deb` | `sudo apt install ./microvm-studio_<version>_amd64.deb`, then open **MicroVM Studio** from your app menu |
| **Any distro** AppImage | `chmod +x MicroVMStudio-x86_64.AppImage`<br>`./MicroVMStudio-x86_64.AppImage --install-helper` (once)<br>`./MicroVMStudio-x86_64.AppImage` |
| **Any distro** tarball | `tar -xzf microvm-studio-linux-x64.tar.gz && cd microvm-studio`<br>`sudo ./install-helper.sh` (once)<br>`./MicroVMStudio` |

You need a CPU with virtualization turned on (`/dev/kvm`) and cgroup v2 (the default on current
distros). The **Host** page checks both.

### Why the one-time helper install?

The app runs as you. Creating network interfaces and launching jailed VMs needs root, so a small
helper does just those things, started through polkit when the app needs it (you are asked for your
password). polkit only runs programs from a root-owned system path, so the helper has to be
installed once. The `.deb` does it for you; the AppImage and tarball use the command above.
The helper stops when you close the app, so no root process is left running. To skip the password
prompt on the next launch, tick **Keep the helper running after I close MicroVM Studio** on the
**Host** page. Your VMs keep running either way.
`--uninstall-helper` (AppImage) or `sudo ./install-helper.sh --uninstall` (tarball) removes it.
Your images and disks in `/var/lib/microvm-studio` are always kept.

## Getting your first VM running

1. Open **Images** and press **Download what I need**. This fetches the kernel and the Alpine
   image from the latest release and checks them against its `SHA256SUMS`. No Docker needed.
2. Open **VMs**, create a VM from that kernel and image, and start it.
3. Use the VM's terminal, or open its services (a web shell and a file browser come with every
   image) at `http://127.0.0.1:7000/vms/<name>/p/<port>/`.

## Looking after a VM

Everything below lives in the VM's detail pane (select it on **VMs**). A running VM is stopped for
the change and started again; its name, address, secrets, egress rules and files are kept.

- **Snapshots** tab: take a copy of the VM's disk and images before a risky change, and restore it
  to go back. Copies take only the space the disk really uses. Deleting a VM deletes its snapshots.
- **Change image…**: move the VM to a newer build of its image and keep what it installed, or to
  another distro with a clean disk (picked for you, with a warning, when the distro differs).
- **Resize disk…**: grow the disk; the filesystem is checked and grown and files stay. Disks
  only grow.
- `reboot` inside the VM restarts it and `poweroff` stops it; neither counts as a crash. Images
  from before 0.1.5 need downloading or rebuilding for this (`reboot -f` works on them already).

<p align="center">
  <img src="docs/screenshots/snapshots-dark.png" width="420" alt="Snapshots tab">
  <img src="docs/screenshots/change-image-dark.png" width="420" alt="Change image form">
</p>

**Host → Host cleanup** lists disks no VM uses (kept from deleted VMs, or files with no record)
with the space each takes, to delete or to attach to a new VM. **Reclaim** there only removes
network and jail leftovers, never disks.

Installing a new version closes a running MicroVM Studio first; VMs keep running and the new
version picks them up.

## Building your own images

An image recipe is a folder with a `Dockerfile` (and optionally a `recipe.json` with a title and
description). On the **Images** page:

- **Build** turns a recipe into an ext4 root filesystem and adds it to the library. Each step
  (Docker build, export, init, ext4) is shown as it happens, with the full log a click away.
- **Customize** copies a recipe into *My recipes* (`~/.local/share/microvm-studio/recipes/`) and
  opens its folder, so you can edit the Dockerfile and press **Build**.
- The page checks the build tools first (Docker and access to it, `make`, `mkfs.ext4`, `fakeroot`)
  and shows the command that fixes anything missing.

![Build in progress](docs/screenshots/images-building.png)

Builds run in `~/.cache/microvm-studio`, never in the install folder, and need no root:
`fakeroot` gives the image root-owned files.

Built-in recipes live in [`images/rootfs/distros/`](images/rootfs/distros/). They all share the
same Go init ([`images/rootfs/init.go`](images/rootfs/init.go)); a new recipe only changes the base
image and what gets installed. From a checkout you can also build from the command line:

```bash
make -C images kernel                 # Firecracker CI kernel → images/build/vmlinux.bin
make -C images rootfs DISTRO=alpine   # → images/build/rootfs-alpine.ext4
```

## Building from source

Needs the .NET 10 SDK, and `clang` + `zlib1g-dev` for the NativeAOT helper.

```bash
sudo ./packaging/install.sh                  # builds and installs the helper (once)
dotnet run --project src/MicroVMStudio.App   # runs the app
```

Release packages:

```bash
packaging/build-packages.sh 0.1.0 dist       # tarball, .deb, AppImage
```

Pushing a `v*` tag runs [`.github/workflows/release.yml`](.github/workflows/release.yml), which
builds the packages and the ready-made images and publishes them as a GitHub release with one
`SHA256SUMS`.

The logo is [`packaging/icons/microvm-studio.svg`](packaging/icons/microvm-studio.svg);
`packaging/icons/render.py` regenerates the PNG and ICO files from it. The screenshots come from
`dotnet run --project tools/Screenshots -- docs/screenshots` (Images page) and
`SHOT_DOCS=1 dotnet run --project tools/Screenshots -- docs/screenshots` (VM screens, light and
dark); `SHOT_AUDIT=1` renders every page in both themes for a contrast check.

## How it fits together

| Part | What it does |
|---|---|
| `src/MicroVMStudio.App` | Avalonia UI, plus a background host: the localhost ingress proxy (port 7000), the VM reconciler and the SQLite store |
| `src/MicroVMStudio.Helper` | The privileged gRPC daemon (NativeAOT) for networking, disks and jailer |
| `src/MicroVMStudio.Core` | Orchestration shared by the UI: images, VMs, disks, routing |
| `images/` | The image pipeline: kernel download and Dockerfile-based rootfs recipes |

[PLAN.md](PLAN.md) has the full design. Website: https://ebundala.github.io/microvm-studio/

## License

MIT, see [LICENSE](LICENSE). The bundled Firecracker and jailer are Apache 2.0; their license
files ship in `licenses/firecracker/`.
