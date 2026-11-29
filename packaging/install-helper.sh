#!/usr/bin/env bash
# install-helper.sh: installs the privileged parts of MicroVM Studio from a
# release tarball or AppImage. The .deb does all of this itself.
#
#   sudo ./install-helper.sh              install or update
#   sudo ./install-helper.sh --uninstall  remove (keeps your images and disks)
#
# Installs: the helper and the bundled firecracker/jailer into
# /usr/libexec/microvm-studio, the polkit policy, and /var/lib/microvm-studio.
# polkit only runs a helper from a root-owned absolute path, which is why this
# step cannot be skipped.
set -euo pipefail

# Payload: the system/ folder next to this script, or the folder given (AppRun
# passes a copy it made outside the AppImage's FUSE mount, which root cannot read).
MODE=install
SRC="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)/system"
case "${1:-}" in
    --uninstall) MODE=uninstall ;;
    "") ;;
    *) SRC="$1" ;;
esac

INSTALL_DIR=/usr/libexec/microvm-studio
POLICY=/usr/share/polkit-1/actions/com.microvmstudio.helper.policy
STATE_DIR=/var/lib/microvm-studio

[[ "$(id -u)" -eq 0 ]] || { echo "Run as root: sudo $0 $*" >&2; exit 1; }

if [[ "$MODE" == uninstall ]]; then
    pkill -f "$INSTALL_DIR/helper" 2>/dev/null || true
    rm -f /run/microvm-studio-helper.sock "$POLICY"
    rm -rf "$INSTALL_DIR"
    echo "Removed the helper. Your images and disks are still in $STATE_DIR."
    exit 0
fi

[[ -x "$SRC/helper" ]] || { echo "No helper found in $SRC" >&2; exit 1; }

install -d -m 0755 "$INSTALL_DIR"
install -m 0755 -o root -g root "$SRC/helper" "$INSTALL_DIR/helper"
install -m 0644 -o root -g root "$SRC/appsettings.json" "$INSTALL_DIR/appsettings.json"
for bin in firecracker jailer; do
    [[ -f "$SRC/$bin" ]] && install -m 0755 -o root -g root "$SRC/$bin" "$INSTALL_DIR/$bin"
done
install -D -m 0644 -o root -g root "$SRC/com.microvmstudio.helper.policy" "$POLICY"

install -d -m 0755 -o root -g root "$STATE_DIR" "$STATE_DIR/images" "$STATE_DIR/disks" \
    "$STATE_DIR/jails" "$STATE_DIR/diagnostics"
install -d -m 0700 -o root -g root "$STATE_DIR/keys"

echo "MicroVM Studio helper installed in $INSTALL_DIR."
[[ -e /dev/kvm ]] || echo "Warning: /dev/kvm is missing. Enable virtualization in your BIOS to run VMs." >&2
command -v pkexec >/dev/null || echo "Note: pkexec is missing (install polkit), or start the helper with: sudo $INSTALL_DIR/helper" >&2
