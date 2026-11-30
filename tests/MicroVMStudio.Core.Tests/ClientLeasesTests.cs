using MicroVMStudio.Helper.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MicroVMStudio.Core.Tests;

/// When the helper decides to exit, depending on its attached apps.
public class ClientLeasesTests
{
    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public int StopCalls;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Interlocked.Increment(ref StopCalls);
    }

    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);

    private static (ClientLeases, FakeLifetime) New()
    {
        var lifetime = new FakeLifetime();
        return (new ClientLeases(lifetime, NullLogger<ClientLeases>.Instance)
        {
            DropGrace = Grace,
            NeverAttachedTimeout = TimeSpan.FromMilliseconds(300),
        }, lifetime);
    }

    private static Task Settle() => Task.Delay(Grace * 3);

    [Fact]
    public async Task App_closing_stops_the_helper_at_once()
    {
        var (leases, life) = New();
        leases.Attach("app", keepRunning: false);
        leases.Leave("app", detached: true);
        await Task.Delay(100);
        Assert.Equal(1, life.StopCalls);
    }

    [Fact]
    public async Task App_crashing_stops_the_helper_after_the_grace_period()
    {
        var (leases, life) = New();
        leases.Attach("app", keepRunning: false);
        leases.Leave("app", detached: false);
        await Task.Delay(Grace / 3);
        Assert.Equal(0, life.StopCalls);
        await Settle();
        Assert.Equal(1, life.StopCalls);
    }

    [Fact]
    public async Task App_coming_back_within_the_grace_period_keeps_the_helper()
    {
        var (leases, life) = New();
        leases.Attach("old", keepRunning: false);
        leases.Leave("old", detached: false);
        leases.Attach("new", keepRunning: false);
        await Settle();
        Assert.Equal(0, life.StopCalls);
    }

    [Fact]
    public async Task Keep_running_survives_the_app_closing()
    {
        var (leases, life) = New();
        leases.Attach("app", keepRunning: true);
        leases.Leave("app", detached: true);
        await Settle();
        Assert.Equal(0, life.StopCalls);
    }

    [Fact]
    public async Task Turning_keep_running_on_while_attached_is_honoured()
    {
        var (leases, life) = New();
        leases.Attach("app", keepRunning: false);
        leases.Update("app", keepRunning: true);
        leases.Leave("app", detached: true);
        await Settle();
        Assert.Equal(0, life.StopCalls);
    }

    [Fact]
    public async Task Helper_stays_while_another_app_is_attached()
    {
        var (leases, life) = New();
        leases.Attach("a", keepRunning: false);
        leases.Attach("b", keepRunning: false);
        leases.Leave("a", detached: true);
        await Settle();
        Assert.Equal(0, life.StopCalls);
        leases.Leave("b", detached: true);
        await Task.Delay(100);
        Assert.Equal(1, life.StopCalls);
    }

    [Fact]
    public async Task Detach_then_stream_end_stops_only_once()
    {
        var (leases, life) = New();
        leases.Attach("app", keepRunning: false);
        leases.Leave("app", detached: true);
        leases.Leave("app", detached: false);   // the Attach stream ending afterwards
        await Settle();
        Assert.Equal(1, life.StopCalls);
    }

    [Fact]
    public async Task Pkexec_launch_that_no_app_attaches_to_gives_up()
    {
        var (leases, life) = New();
        leases.StartNeverAttachedTimer();
        await Settle();
        Assert.Equal(1, life.StopCalls);
    }

    [Fact]
    public async Task Pkexec_launch_with_an_app_attached_does_not_give_up()
    {
        var (leases, life) = New();
        leases.StartNeverAttachedTimer();
        leases.Attach("app", keepRunning: false);
        await Settle();
        Assert.Equal(0, life.StopCalls);
    }
}
