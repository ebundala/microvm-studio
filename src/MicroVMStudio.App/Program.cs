using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using MicroVMStudio.Core;
using MicroVMStudio.Core.Helper;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MicroVMStudio.App;

sealed class Program
{
    /// <summary>
    /// The background host: Kestrel + ingress proxy, log collector, reconciler,
    /// SQLite writer. Exposed statically because Avalonia constructs views
    /// itself and has no DI container of its own to resolve them through.
    /// </summary>
    public static WebApplication Host { get; private set; } = null!;

    [STAThread]
    public static int Main(string[] args)
    {
        // Before anything binds a port: closes an older copy that is still
        // running (an upgrade), or stops here if this version already is.
        if (!InstanceGuard.Acquire(AppVersion.Current)) return 0;

        try
        {
            Host = StudioHost.Build();

            // Started synchronously *before* Avalonia so a bind failure on the
            // proxy port is a startup error the user sees, rather than an
            // exception swallowed by a fire-and-forget background task.
            StudioHost.InitializeDatabaseAsync(Host).GetAwaiter().GetResult();
            // Before the first helper connect, which sends it to the helper.
            Host.Services.GetRequiredService<HelperPreferences>().LoadAsync().GetAwaiter().GetResult();
            Host.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"MicroVM Studio failed to start: {ex.Message}");
            Console.Error.WriteLine(ex);
            InstanceGuard.Release();
            return 1;
        }

        var exitCode = 0;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            // Must not escape Main. An unhandled exception starts process exit
            // while the web host is still running; its console lifetime then waits
            // for a clean host stop that never comes, and the app hangs with a
            // frozen window. Logging and falling through to the cleanup below
            // lets the process actually end.
            Console.Error.WriteLine($"MicroVM Studio UI failed: {ex}");
            exitCode = 1;
        }
        finally
        {
            // Stopping the host does not stop the VMs: jailer is reparented to
            // init and keeps running, and the next launch adopts it.
            //
            // Last resort: if cleanup itself wedges, end the process anyway. A
            // window that will not close is worse than a skipped graceful stop.
            var watchdog = new Thread(() =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(15));
                Console.Error.WriteLine("Shutdown took over 15s; exiting without finishing it.");
                Environment.Exit(2);
            }) { IsBackground = true, Name = "shutdown watchdog" };
            watchdog.Start();

            try
            {
                // The supervisor's helper thread is deliberately IsBackground=false
                // (PR_SET_PDEATHSIG binds to the creating thread), so it blocks
                // process exit until the helper is asked to stop. Without this the
                // window closes but the process lives on, still holding the proxy
                // port — which then fails the next launch with "address in use".
                Host.Services.GetRequiredService<HelperSupervisor>().Stop();

                // Run the async stop on the thread pool, not here. This thread is
                // Avalonia's UI thread and still carries its synchronization
                // context, which nothing processes once the window has closed:
                // any await inside StopAsync that resumes on it waits forever,
                // timeout or not. That deadlock is what kept the process alive.
                Task.Run(async () =>
                {
                    await Host.StopAsync(TimeSpan.FromSeconds(5));
                    // Disposing releases the console lifetime's shutdown block,
                    // so nothing is left waiting on a host that has stopped.
                    await Host.DisposeAsync();
                }).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Shutdown warning: {ex.Message}");
            }
            InstanceGuard.Release();
        }

        return exitCode;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
