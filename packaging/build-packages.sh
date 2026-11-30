#!/usr/bin/env bash
# Builds the release files for one version into an output folder:
#   microvm-studio-linux-x64.tar.gz      app + images pipeline + install-helper.sh
#   microvm-studio_<version>_amd64.deb   everything, helper and polkit policy included
#   MicroVMStudio-x86_64.AppImage        run anywhere; --install-helper for the one-time setup
#   SHA256SUMS
#
# Usage: packaging/build-packages.sh <version> [output-dir]   (version without the leading "v")
# Needs: dotnet SDK 10, clang + zlib1g-dev (NativeAOT helper), dpkg-deb,
#        desktop-file-validate (desktop-file-utils), curl, git.
set -euo pipefail
umask 022

VERSION="${1:?usage: $0 <version> [output-dir]}"
VERSION="${VERSION#v}"
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/.." && pwd)"
OUT="$(mkdir -p "${2:-$ROOT/dist}" && cd "${2:-$ROOT/dist}" && pwd)"
PKG="$ROOT/packaging"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

# Firecracker and jailer are bundled so a fresh machine needs no manual download.
FIRECRACKER_VERSION=v1.15.1
FIRECRACKER_SHA256=d4a32ab2322d887ca1bc4a4e7afa9cc35393e6362dfc2b3becb389d362e4275a
APPIMAGETOOL_URL="https://github.com/AppImage/appimagetool/releases/download/1.9.0/appimagetool-x86_64.AppImage"

for tool in dotnet dpkg-deb desktop-file-validate curl git clang; do
    command -v "$tool" > /dev/null || { echo "missing tool: $tool" >&2; exit 1; }
done

echo "==> App ($VERSION): self-contained single file"
dotnet publish "$ROOT/src/MicroVMStudio.App/MicroVMStudio.App.csproj" -c Release -r linux-x64 \
    --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:Version="$VERSION" -o "$WORK/app"

echo "==> Helper: NativeAOT"
dotnet publish "$ROOT/src/MicroVMStudio.Helper/MicroVMStudio.Helper.csproj" -c Release -r linux-x64 \
    --self-contained true -p:PublishAot=true -p:DebugType=none -p:Version="$VERSION" -o "$WORK/helper"

echo "==> Firecracker $FIRECRACKER_VERSION"
curl -fsSL -o "$WORK/fc.tgz" \
    "https://github.com/firecracker-microvm/firecracker/releases/download/$FIRECRACKER_VERSION/firecracker-$FIRECRACKER_VERSION-x86_64.tgz"
echo "$FIRECRACKER_SHA256  $WORK/fc.tgz" | sha256sum -c -
tar -xzf "$WORK/fc.tgz" -C "$WORK"
FC_DIR="$WORK/release-$FIRECRACKER_VERSION-x86_64"

# One staged tree; every format is laid out from it.
#   lib/        → /usr/lib/microvm-studio       (app, images/, install-helper.sh, system/)
#   system/     → /usr/libexec/microvm-studio   (root-owned: helper, firecracker, jailer)
LIB="$WORK/lib"
SYS="$LIB/system"
mkdir -p "$LIB" "$SYS" "$LIB/licenses/firecracker"
# Native libraries are inside the single file; what else lands in the publish
# folder (EF design-time BuildHost-*, a static SQLite .a) is build leftovers.
install -m755 "$WORK/app/MicroVMStudio.App" "$LIB/MicroVMStudio"
install -m755 "$WORK/helper/microvm-studio-helper" "$SYS/helper"
install -m644 "$ROOT/src/MicroVMStudio.Helper/appsettings.json" "$SYS/appsettings.json"
install -m644 "$PKG/com.microvmstudio.helper.policy" "$SYS/"
install -m755 "$FC_DIR/firecracker-$FIRECRACKER_VERSION-x86_64" "$SYS/firecracker"
install -m755 "$FC_DIR/jailer-$FIRECRACKER_VERSION-x86_64" "$SYS/jailer"
cp "$FC_DIR/LICENSE" "$FC_DIR/NOTICE" "$FC_DIR/THIRD-PARTY" "$LIB/licenses/firecracker/"
install -m755 "$PKG/install-helper.sh" "$LIB/install-helper.sh"

# The image pipeline: tracked files only, so local builds and private recipes stay out.
(cd "$ROOT" && git ls-files -z images ':!images/build') | (cd "$ROOT" && xargs -0 cp --parents -t "$LIB")
echo "$VERSION" > "$LIB/VERSION"

install_icons() {   # $1 = destination root (…/share)
    local s
    for s in 16 24 32 48 64 128 256 512; do
        install -Dm644 "$PKG/icons/microvm-studio-$s.png" "$1/icons/hicolor/${s}x${s}/apps/microvm-studio.png"
    done
    install -Dm644 "$PKG/icons/microvm-studio.svg" "$1/icons/hicolor/scalable/apps/microvm-studio.svg"
}

echo "==> Tarball"
TAR="$WORK/tar/microvm-studio"
mkdir -p "$TAR"
cp -a "$LIB/." "$TAR/"
cp "$PKG/microvm-studio.desktop" "$PKG/icons/microvm-studio-256.png" "$TAR/"
[ -f "$ROOT/README.md" ] && cp "$ROOT/README.md" "$TAR/"
tar -czf "$OUT/microvm-studio-linux-x64.tar.gz" -C "$WORK/tar" microvm-studio

echo "==> Debian package"
DEB="$WORK/deb"
mkdir -p "$DEB/usr/lib/microvm-studio" "$DEB/usr/libexec/microvm-studio" "$DEB/usr/bin"
cp -a "$LIB/." "$DEB/usr/lib/microvm-studio/"
rm -rf "$DEB/usr/lib/microvm-studio/system" "$DEB/usr/lib/microvm-studio/install-helper.sh"
for f in helper appsettings.json firecracker jailer; do
    install -m "$([ "$f" = appsettings.json ] && echo 644 || echo 755)" "$SYS/$f" "$DEB/usr/libexec/microvm-studio/$f"
done
install -Dm644 "$SYS/com.microvmstudio.helper.policy" "$DEB/usr/share/polkit-1/actions/com.microvmstudio.helper.policy"
ln -s ../lib/microvm-studio/MicroVMStudio "$DEB/usr/bin/microvm-studio"
install -Dm644 "$PKG/microvm-studio.desktop" "$DEB/usr/share/applications/microvm-studio.desktop"
install_icons "$DEB/usr/share"
mkdir -p "$DEB/usr/share/doc/microvm-studio"
cp -r "$LIB/licenses/firecracker" "$DEB/usr/share/doc/microvm-studio/"
mkdir -p "$DEB/DEBIAN"
cat > "$DEB/DEBIAN/control" <<CONTROL
Package: microvm-studio
Version: $VERSION
Architecture: amd64
Maintainer: ebundala <https://github.com/ebundala/microvm-studio>
Installed-Size: $(du -sk "$DEB/usr" | cut -f1)
Depends: libc6, libgcc-s1, libstdc++6, zlib1g, libfontconfig1, libx11-6, libice6, libsm6, iproute2, iptables, e2fsprogs, coreutils, pkexec | policykit-1
Recommends: docker.io | docker-ce, make, fakeroot, curl
Section: devel
Priority: optional
Homepage: https://github.com/ebundala/microvm-studio
Description: Build images and run Firecracker microVMs on your desktop
 MicroVM Studio is a desktop app for running Firecracker microVMs locally:
 download or build root filesystem images from Dockerfile recipes, create
 VMs from them, start and stop them, open a terminal inside, and reach
 their web services on localhost. Firecracker and jailer are included.
CONTROL
cat > "$DEB/DEBIAN/postinst" <<'POSTINST'
#!/bin/sh
set -e
if [ "$1" = configure ]; then
    install -d -m 0755 /var/lib/microvm-studio /var/lib/microvm-studio/images \
        /var/lib/microvm-studio/disks /var/lib/microvm-studio/jails /var/lib/microvm-studio/diagnostics
    install -d -m 0700 /var/lib/microvm-studio/keys
    command -v update-desktop-database >/dev/null && update-desktop-database -q || true
    command -v gtk-update-icon-cache >/dev/null && gtk-update-icon-cache -q /usr/share/icons/hicolor || true
fi
exit 0
POSTINST
# preinst runs before the files are replaced, also when upgrading from a version
# whose prerm did not do this, so it is where a running copy gets closed.
{
    printf '#!/bin/sh\nset -e\n'
    cat "$PKG/deb/stop-running-app.sh"
    cat <<'PREINST'
case "$1" in
    install|upgrade) stop_running_app ;;
esac
exit 0
PREINST
} > "$DEB/DEBIAN/preinst"
{
    printf '#!/bin/sh\nset -e\n'
    cat "$PKG/deb/stop-running-app.sh"
    cat <<'PRERM'
# Close the app first so it can stop its own helper, then make sure the helper
# is gone so its files can be replaced. VMs keep running: jailer is reparented
# to init and the next launch adopts them.
case "$1" in
    remove|upgrade|deconfigure) stop_running_app ;;
esac
pkill -f /usr/libexec/microvm-studio/helper 2>/dev/null || true
exit 0
PRERM
} > "$DEB/DEBIAN/prerm"
cat > "$DEB/DEBIAN/postrm" <<'POSTRM'
#!/bin/sh
set -e
if [ "$1" = purge ]; then
    echo "Your images and disks are kept in /var/lib/microvm-studio; remove it yourself if you no longer need them."
fi
exit 0
POSTRM
chmod 755 "$DEB/DEBIAN/preinst" "$DEB/DEBIAN/postinst" "$DEB/DEBIAN/prerm" "$DEB/DEBIAN/postrm"
dpkg-deb --root-owner-group -Zxz --build "$DEB" "$OUT/microvm-studio_${VERSION}_amd64.deb"

echo "==> AppImage"
APPDIR="$WORK/MicroVMStudio.AppDir"
mkdir -p "$APPDIR/usr/lib/microvm-studio"
cp -a "$LIB/." "$APPDIR/usr/lib/microvm-studio/"
install -m755 "$PKG/AppRun" "$APPDIR/AppRun"
install -Dm644 "$PKG/microvm-studio.desktop" "$APPDIR/microvm-studio.desktop"
install -Dm644 "$PKG/icons/microvm-studio-256.png" "$APPDIR/microvm-studio.png"
install_icons "$APPDIR/usr/share"
TOOL="${APPIMAGETOOL:-$WORK/appimagetool}"
if [ ! -x "$TOOL" ]; then
    curl -fsSL -o "$TOOL" "$APPIMAGETOOL_URL"
    chmod +x "$TOOL"
fi
ARCH=x86_64 APPIMAGE_EXTRACT_AND_RUN=1 VERSION="$VERSION" \
    "$TOOL" --no-appstream "$APPDIR" "$OUT/MicroVMStudio-x86_64.AppImage"

echo "==> Checksums"
(cd "$OUT" && sha256sum microvm-studio-linux-x64.tar.gz "microvm-studio_${VERSION}_amd64.deb" \
    MicroVMStudio-x86_64.AppImage > SHA256SUMS.packages)
cat "$OUT/SHA256SUMS.packages"
