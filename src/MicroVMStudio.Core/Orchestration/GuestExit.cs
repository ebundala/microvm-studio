namespace MicroVMStudio.Core.Orchestration;

public enum GuestExitKind
{
    /// The guest died: kernel panic, init exited, or Firecracker was killed.
    Crash,
    /// The guest asked to restart (`reboot`, `reboot -f`, Ctrl-Alt-Del).
    Reboot,
    /// The guest asked to power off (`poweroff`, `halt`).
    PowerOff,
}

/// <summary>
/// Why a VM's Firecracker process exited, read from the end of its serial
/// console log (written by the helper to diagnostics/&lt;vm&gt;-console.log).
///
/// Firecracker has no power-off: every guest-initiated stop, a panic included
/// (the kernel boots with <c>panic=1 reboot=k</c>), ends in the same keyboard
/// controller reset and the process exiting. The console says which it was.
/// The markers come from mvm-init, which handles reboot/halt/poweroff; the
/// kernel's own "reboot: Restarting system" covers `reboot -f` and images
/// with another init.
/// </summary>
public static class GuestExit
{
    public const string RebootMarker = "[mvm-init] lifecycle: reboot";
    public const string PowerOffMarker = "[mvm-init] lifecycle: poweroff";

    private const int TailBytes = 64 * 1024;

    public static GuestExitKind Classify(string consoleLogPath)
    {
        string tail;
        try
        {
            using var stream = new FileStream(consoleLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Seek(Math.Max(0, stream.Length - TailBytes), SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            tail = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GuestExitKind.Crash;   // no evidence of a clean request
        }

        return ClassifyText(tail);
    }

    public static GuestExitKind ClassifyText(string tail)
    {
        // A panic wins over any earlier request: a guest that panicked while
        // shutting down still crashed.
        if (tail.Contains("Kernel panic", StringComparison.Ordinal)
            || tail.Contains("Attempted to kill init", StringComparison.Ordinal))
        {
            return GuestExitKind.Crash;
        }

        if (tail.Contains(PowerOffMarker, StringComparison.Ordinal)) return GuestExitKind.PowerOff;

        if (tail.Contains(RebootMarker, StringComparison.Ordinal)
            || tail.Contains("reboot: Restarting system", StringComparison.Ordinal))
        {
            return GuestExitKind.Reboot;
        }

        // The kernel's message for poweroff -f / halt -f. Firecracker usually
        // keeps running after a bare halt, but if it does exit, honour it.
        if (tail.Contains("reboot: Power down", StringComparison.Ordinal)
            || tail.Contains("reboot: System halted", StringComparison.Ordinal))
        {
            return GuestExitKind.PowerOff;
        }

        return GuestExitKind.Crash;
    }
}
