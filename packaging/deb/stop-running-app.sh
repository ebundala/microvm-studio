# stop_running_app: asks every running MicroVM Studio from this package to quit,
# so an upgrade or removal never leaves an old copy running from deleted files.
# Sourced into the .deb's preinst and prerm by packaging/build-packages.sh.
#
# SIGTERM makes the app close its window and shut down cleanly; running VMs keep
# going and the next launch adopts them. Anything still alive after 15 s is
# killed. APP_EXE can be overridden for testing.
stop_running_app() {
    exe="${APP_EXE:-/usr/lib/microvm-studio/MicroVMStudio}"
    pids=""
    for link in /proc/[0-9]*/exe; do
        target=$(readlink "$link" 2>/dev/null) || continue
        case "$target" in
            "$exe" | "$exe (deleted)")
                pid=${link#/proc/}; pids="$pids ${pid%/exe}" ;;
        esac
    done
    [ -n "$pids" ] || return 0

    echo "Closing the running MicroVM Studio (pid$pids) so the new version can start. Your VMs keep running."
    # shellcheck disable=SC2086
    kill -TERM $pids 2>/dev/null || true
    i=0
    while [ $i -lt 30 ]; do
        alive=""
        for pid in $pids; do kill -0 "$pid" 2>/dev/null && alive="$alive $pid"; done
        [ -n "$alive" ] || return 0
        sleep 0.5
        i=$((i + 1))
    done
    echo "MicroVM Studio (pid$alive) did not close within 15 s; ending it."
    # shellcheck disable=SC2086
    kill -KILL $alive 2>/dev/null || true
    return 0
}
