using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MicroVMStudio.Core.Helper;

/// <summary>
/// Owns the lifetime of the privileged helper process.
///
/// Three hard constraints from polkit's implementation shape this class, and
/// violating any of them breaks the helper in ways that look like random
/// failures much later:
///
///  1. pkexec authorizes <c>getppid()</c> and refuses with "Refusing to render
///     service to dead parents" if it has been reparented to init. So we never
///     double-fork, never setsid, and the app must outlive the helper.
///
///  2. pkexec sets <c>PR_SET_PDEATHSIG</c>, and the kernel's notion of "parent"
///     there is the *creating thread*, not the process. .NET retires idle
///     threadpool threads, so launching from a threadpool thread would have the
///     helper SIGTERM'd minutes later for no visible reason. Hence the
///     dedicated non-background thread below.
///
///  3. polkit requires the exec target to be an absolute, root-owned path, so
///     the binary must be installed by packaging/install.sh — it cannot be run
///     out of the build directory.
///
/// Consequence for shutdown: pkexec execs the helper in place, so the child we
/// hold is a root process and <c>Process.Kill</c> fails with EPERM. The only
/// way an unprivileged app can stop it is to end the supervisor thread, which
/// makes the kernel deliver pkexec's PDEATHSIG (SIGTERM) to the helper.
/// </summary>
public sealed class HelperSupervisor(
    HelperClient client,
    IOptions<StudioOptions> options,
    ILogger<HelperSupervisor> logger) : IDisposable
{
    private readonly StudioOptions _options = options.Value;
    private readonly Lock _gate = new();

    private Thread? _thread;
    private Process? _process;
    private CancellationTokenSource? _stopRequested;
    private volatile bool _disposed;

    /// <summary>Raised for each line the helper writes to stdout/stderr.</summary>
    public event Action<string>? OutputReceived;

    /// <summary>Raised when the helper exits, with its exit code.</summary>
    public event Action<int>? Exited;

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _process is { HasExited: false };
        }
    }

    /// <summary>
    /// Launches the helper via pkexec (prompting the user for a password) and
    /// waits for it to answer on its socket. If a helper is already listening —
    /// started by a previous session or manually with sudo — this connects to it
    /// instead of starting a second one.
    /// </summary>
    /// <summary>The one command that installs the helper, for the way this copy was installed.</summary>
    public static string InstallHint()
    {
        // AppImage: its runtime sets APPIMAGE; AppRun knows how to install the
        // helper from inside the image.
        if (Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } appImage)
        {
            return $"\"{appImage}\" --install-helper";
        }

        // Tarball: install-helper.sh ships next to the binary.
        var script = Path.Combine(AppContext.BaseDirectory, "install-helper.sh");
        if (File.Exists(script)) return $"sudo \"{script}\"";

        return "sudo ./packaging/install.sh   (from a source checkout)";
    }

    public async Task<bool> EnsureRunningAsync(CancellationToken ct = default)
    {
        if (await TryConnectExistingAsync(ct)) return true;

        if (!File.Exists(_options.HelperBinaryPath))
        {
            throw new HelperUnavailableException(
                $"The privileged helper is not installed ({_options.HelperBinaryPath} is missing). "
                + $"Install it once with:  {InstallHint()}");
        }

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        bool alreadySupervising;
        lock (_gate)
        {
            alreadySupervising = _thread is { IsAlive: true };
            if (!alreadySupervising)
            {
                _stopRequested?.Dispose();
                var stop = _stopRequested = new CancellationTokenSource();

                // IsBackground=false: this thread must outlive any threadpool
                // churn, because PR_SET_PDEATHSIG is bound to it (see remarks).
                _thread = new Thread(() => RunHelperThread(started, stop.Token))
                {
                    IsBackground = false,
                    Name = "helper-supervisor",
                };
                _thread.Start();
            }
        }

        if (alreadySupervising) return await TryConnectExistingAsync(ct);

        // pkexec blocks on the password dialog, so allow a generous window.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));

        try
        {
            await started.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HelperUnavailableException("Timed out waiting for the helper to start.");
        }

        return await WaitForSocketAsync(ct);
    }

    private void RunHelperThread(TaskCompletionSource<bool> started, CancellationToken stopRequested)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/pkexec",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(_options.HelperBinaryPath);
            psi.Environment["MVM_HELPER_SOCKET"] = _options.HelperSocketPath;

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (e.Data is not null) Emit(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) Emit(e.Data); };
            proc.Exited += (_, _) =>
            {
                var code = proc.ExitCode;
                logger.LogWarning("Helper exited with code {Code}", code);
                client.Reset();
                Exited?.Invoke(code);
            };

            if (!proc.Start())
            {
                started.TrySetException(new HelperUnavailableException("Failed to start pkexec."));
                return;
            }

            lock (_gate) _process = proc;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            started.TrySetResult(true);

            // Block this thread for the helper's entire lifetime. This is the
            // whole point of the dedicated thread: the creating thread must stay
            // alive or PR_SET_PDEATHSIG fires. Stop() cancels the wait so the
            // thread can end — deliberately firing PDEATHSIG — instead of this
            // non-background thread blocking process exit forever.
            try
            {
                proc.WaitForExitAsync(stopRequested).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (proc.ExitCode == 127)
            {
                // pkexec's "no polkit agent / not authorized" exit code — the
                // common case on headless SSH sessions and bare tiling WMs.
                logger.LogError(
                    "pkexec could not authenticate (exit 127). No polkit agent appears to be running. "
                    + "Start the helper manually with: sudo {Path}", _options.HelperBinaryPath);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Helper supervisor thread failed");
            started.TrySetException(ex);
        }
        finally
        {
            lock (_gate) _process = null;
        }
    }

    private void Emit(string line)
    {
        logger.LogDebug("[helper] {Line}", line);
        OutputReceived?.Invoke(line);
    }

    private async Task<bool> TryConnectExistingAsync(CancellationToken ct)
    {
        if (!File.Exists(_options.HelperSocketPath)) return false;
        try
        {
            await client.ConnectAsync(ct);
            logger.LogInformation("Connected to an already-running helper at {Path}",
                _options.HelperSocketPath);
            return true;
        }
        catch (HelperUnavailableException)
        {
            // Stale socket file with nothing behind it — fall through to launch.
            return false;
        }
    }

    private async Task<bool> WaitForSocketAsync(CancellationToken ct)
    {
        // The helper has to bind and then chown the socket before we can use it.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (!IsRunning && _process is not null) return false;

            if (File.Exists(_options.HelperSocketPath))
            {
                try
                {
                    await client.ConnectAsync(ct);
                    return true;
                }
                catch (HelperUnavailableException)
                {
                    // Bound but not yet chowned, or still starting.
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        }

        throw new HelperUnavailableException(
            $"Helper did not begin listening on {_options.HelperSocketPath} within 10s.");
    }

    /// <summary>
    /// Stops the helper. Running VMs are unaffected: jailer is reparented to
    /// init and keeps running, and the app adopts them on next launch.
    /// </summary>
    public void Stop()
    {
        Process? proc;
        Thread? thread;
        CancellationTokenSource? stop;
        lock (_gate)
        {
            proc = _process;
            thread = _thread;
            stop = _stopRequested;
        }

        // Tell the helper this app is leaving. It exits now, unless the user
        // chose to keep it running (Host page), in which case it stays for the
        // next launch.
        client.Detach();

        if (client.KeepRunning)
        {
            // Leave it be: no cancel, no wait. The supervising thread must not
            // hold the process open either, so let it end with the process.
            if (thread is { IsAlive: true }) thread.IsBackground = true;
            logger.LogInformation("Leaving the helper running, as chosen on the Host page.");
            return;
        }

        // Not under _gate: the supervisor thread takes _gate in its finally, so
        // joining it while holding the lock would deadlock.
        try
        {
            stop?.Cancel();
            if (thread is not null && thread != Thread.CurrentThread)
            {
                thread.Join(TimeSpan.FromSeconds(2));
            }

            // The helper was told to exit by Detach above. Wait for it to finish
            // its graceful shutdown. If it doesn't, the process can still exit;
            // a helper with no client exits by itself shortly after.
            if (proc is { HasExited: false } && !proc.WaitForExit(5000))
            {
                logger.LogWarning(
                    "Helper (pid {Pid}) still running 5s after stop; the next launch will reconnect to it.",
                    proc.Id);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to stop the helper cleanly");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
