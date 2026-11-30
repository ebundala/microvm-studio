namespace MicroVMStudio.Helper.Services;

/// <summary>
/// Keeps the helper alive exactly as long as an app is using it.
///
/// Each app holds an Attach stream open while it runs. When the last client
/// is gone the helper exits, unless that client asked to keep it running:
///   - Detach (the app closing normally): exit now.
///   - The stream dropping without a Detach (the app crashed or was killed):
///     exit after <see cref="DropGrace"/>, so an app that is restarting can
///     attach again first.
/// A helper launched by pkexec that no app ever attaches to (the app died
/// during start-up) gives up after <see cref="NeverAttachedTimeout"/>. One
/// started by hand with sudo waits for its first client however long it takes.
///
/// This replaces relying on PR_SET_PDEATHSIG through pkexec, which in practice
/// left the helper running as root after the app had closed.
/// </summary>
public sealed class ClientLeases(IHostApplicationLifetime lifetime, ILogger<ClientLeases> logger)
{
    public TimeSpan DropGrace { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan NeverAttachedTimeout { get; init; } = TimeSpan.FromMinutes(3);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, bool> _clients = [];
    private bool _everAttached;
    private CancellationTokenSource? _pendingExit;

    public int Count
    {
        get { lock (_gate) return _clients.Count; }
    }

    public void Attach(string clientId, bool keepRunning)
    {
        lock (_gate)
        {
            _clients[clientId] = keepRunning;
            _everAttached = true;
            _pendingExit?.Cancel();
            _pendingExit = null;
        }
        logger.LogInformation("Client {Client} attached (keep running after it leaves: {Keep}); {Count} attached",
            clientId, keepRunning, Count);
    }

    public void Update(string clientId, bool keepRunning)
    {
        lock (_gate)
        {
            if (!_clients.ContainsKey(clientId)) return;
            _clients[clientId] = keepRunning;
        }
        logger.LogInformation("Client {Client}: keep running after it leaves = {Keep}", clientId, keepRunning);
    }

    /// <summary>A client is gone. <paramref name="detached"/>: it said so, rather than its stream dropping.</summary>
    public void Leave(string clientId, bool detached)
    {
        bool keep;
        lock (_gate)
        {
            if (!_clients.Remove(clientId, out keep)) return;
            if (_clients.Count > 0) return;
        }

        if (keep)
        {
            logger.LogInformation("Last client {Client} left and asked to keep the helper running", clientId);
            return;
        }

        if (detached)
        {
            logger.LogInformation("Last client {Client} closed; helper exiting", clientId);
            ScheduleExit(TimeSpan.Zero, "last client closed");
        }
        else
        {
            logger.LogInformation("Last client {Client} disconnected; exiting in {Grace}s unless it comes back",
                clientId, DropGrace.TotalSeconds);
            ScheduleExit(DropGrace, "last client disconnected");
        }
    }

    /// <summary>For a pkexec launch: exit if no app ever attaches.</summary>
    public void StartNeverAttachedTimer()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(NeverAttachedTimeout);
            bool idle;
            lock (_gate) idle = !_everAttached;
            if (idle)
            {
                logger.LogWarning("No app attached within {Minutes} minutes of start; helper exiting",
                    NeverAttachedTimeout.TotalMinutes);
                lifetime.StopApplication();
            }
        });
    }

    private void ScheduleExit(TimeSpan delay, string reason)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            _pendingExit?.Cancel();
            cts = _pendingExit = new CancellationTokenSource();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;   // a client attached meanwhile
            }

            lock (_gate)
            {
                if (cts.IsCancellationRequested || _clients.Count > 0) return;
            }
            logger.LogInformation("Helper stopping: {Reason}", reason);
            lifetime.StopApplication();
        });
    }
}
