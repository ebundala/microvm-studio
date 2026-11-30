using MicroVMStudio.Core.Orchestration;
using Xunit;

namespace MicroVMStudio.Core.Tests;

/// The fixtures are real serial console tails from Firecracker, the same
/// alpine image running `reboot` from its boot hook: once with the old init
/// (no signal handling: PID 1 exits and the kernel panics) and once with the
/// current one.
public class GuestExitTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Reboot_from_inside_the_guest_is_a_reboot() =>
        Assert.Equal(GuestExitKind.Reboot, GuestExit.ClassifyText(Fixture("console-reboot.log")));

    [Fact]
    public void Kernel_panic_is_a_crash() =>
        Assert.Equal(GuestExitKind.Crash, GuestExit.ClassifyText(Fixture("console-panic.log")));

    [Fact]
    public void Poweroff_request_is_a_poweroff() =>
        Assert.Equal(GuestExitKind.PowerOff, GuestExit.ClassifyText(
            "[mvm-init] lifecycle: poweroff requested (user defined signal 2)\n[    2.1] reboot: Restarting system\n"));

    [Fact]
    public void Forced_reboot_without_init_is_a_reboot() =>
        Assert.Equal(GuestExitKind.Reboot, GuestExit.ClassifyText("[   12.5] reboot: Restarting system\n"));

    [Fact]
    public void Panic_during_a_requested_reboot_is_still_a_crash() =>
        Assert.Equal(GuestExitKind.Crash, GuestExit.ClassifyText(
            "[mvm-init] lifecycle: reboot requested (terminated)\n[    4.0] Kernel panic - not syncing: VFS\n"));

    [Fact]
    public void No_console_output_is_a_crash() =>
        Assert.Equal(GuestExitKind.Crash, GuestExit.ClassifyText(""));

    [Fact]
    public void Missing_console_log_is_a_crash() =>
        Assert.Equal(GuestExitKind.Crash, GuestExit.Classify("/nonexistent/console.log"));
}
