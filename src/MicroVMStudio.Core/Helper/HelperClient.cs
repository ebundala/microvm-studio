using System.Net.Sockets;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mvm.Helper.V1;

namespace MicroVMStudio.Core.Helper;

/// <summary>
/// gRPC client for the privileged helper, over its Unix domain socket.
///
/// The channel is created lazily and rebuilt on reconnect, because the helper's
/// lifetime is tied to the app's: if the user cancels the polkit prompt or the
/// helper dies, every call must fail fast with a clear signal rather than
/// hanging on a dead socket.
/// </summary>
public sealed class HelperClient(
    IOptions<StudioOptions> options,
    ILogger<HelperClient> logger) : IDisposable
{
    private readonly StudioOptions _options = options.Value;
    private readonly Lock _gate = new();

    private GrpcChannel? _channel;
    private VmHelper.VmHelperClient? _client;
    private CancellationTokenSource? _lease;

    /// Identifies this app process to the helper's lease tracking.
    private readonly string _clientId = Guid.NewGuid().ToString("N");

    public bool IsConnected { get; private set; }

    /// Whether the helper should keep running after this app closes. Set from
    /// the saved preference at start-up (see HelperPreferences).
    public bool KeepRunning { get; set; }

    /// <summary>Raised whenever connectivity changes, so the UI can show a banner.</summary>
    public event Action<bool>? ConnectionChanged;

    public VmHelper.VmHelperClient Client
    {
        get
        {
            lock (_gate)
            {
                return _client ?? throw new HelperUnavailableException(
                    "The privileged helper is not connected. Start it from the Host view.");
            }
        }
    }

    /// <summary>
    /// Connects to the helper socket and verifies it answers. Safe to call
    /// repeatedly; an already-working connection is left alone.
    /// </summary>
    public async Task<PingResponse> ConnectAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_options.HelperSocketPath))
        {
            SetConnected(false);
            throw new HelperUnavailableException(
                $"Helper socket not found at {_options.HelperSocketPath}.");
        }

        lock (_gate)
        {
            if (_client is null)
            {
                _channel = BuildChannel(_options.HelperSocketPath);
                _client = new VmHelper.VmHelperClient(_channel);
            }
        }

        try
        {
            var pong = await Client.PingAsync(new Empty(),
                deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
            SetConnected(true);
            StartLease();
            logger.LogInformation(
                "Helper connected: version={Version} firecracker={Fc} jailer={Jailer} kvm={Kvm} cgroup2={Cg} egress={Egress}",
                pong.Version, pong.FirecrackerPresent, pong.JailerPresent,
                pong.KvmAccessible, pong.CgroupV2, pong.EgressInterface);
            return pong;
        }
        catch (Exception ex)
        {
            Reset();
            SetConnected(false);
            throw new HelperUnavailableException($"Helper did not answer: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Holds an Attach stream open for as long as this app is connected. The
    /// helper exits when its last client is gone (see ClientLeases in the
    /// helper), so this is what keeps it alive, and what lets it go when the
    /// app crashes. Idempotent; restarted by the next ConnectAsync after a drop.
    /// </summary>
    private void StartLease()
    {
        CancellationTokenSource lease;
        VmHelper.VmHelperClient client;
        lock (_gate)
        {
            if (_lease is not null || _client is null) return;
            lease = _lease = new CancellationTokenSource();
            client = _client;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var call = client.Attach(
                    new AttachRequest { ClientId = _clientId, KeepRunning = KeepRunning },
                    cancellationToken: lease.Token);
                await foreach (var _ in call.ResponseStream.ReadAllAsync(lease.Token)) { }
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
            {
                logger.LogInformation("The running helper predates client leases; it will not exit with the app.");
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException)
            {
                // Helper went away or we are leaving; the next connect re-attaches.
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_lease, lease)) _lease = null;
                }
                lease.Dispose();
            }
        });
    }

    /// <summary>Changes whether the helper keeps running after this app closes.</summary>
    public async Task SetKeepRunningAsync(bool keep, CancellationToken ct = default)
    {
        KeepRunning = keep;
        if (!IsConnected) return;   // sent with the next Attach instead
        try
        {
            await Client.UpdateAttachAsync(new AttachRequest { ClientId = _clientId, KeepRunning = keep },
                deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            // Older helper without leases: nothing to update.
        }
    }

    /// <summary>
    /// Tells the helper this app is closing. Without KeepRunning it exits right
    /// away. Best effort and bounded: closing the app must not hang on it.
    /// </summary>
    public void Detach()
    {
        VmHelper.VmHelperClient? client;
        lock (_gate) client = _client;
        if (client is not null && IsConnected)
        {
            try
            {
                client.Detach(new DetachRequest { ClientId = _clientId },
                    deadline: DateTime.UtcNow.AddSeconds(2));
            }
            catch (RpcException)
            {
                // Gone already, or an older helper without leases.
            }
        }

        lock (_gate)
        {
            _lease?.Cancel();
            _lease = null;
        }
    }

    /// <summary>Drops the channel so the next ConnectAsync builds a fresh one.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _lease?.Cancel();
            _lease = null;
            _channel?.Dispose();
            _channel = null;
            _client = null;
        }
    }

    private void SetConnected(bool value)
    {
        if (IsConnected == value) return;
        IsConnected = value;
        ConnectionChanged?.Invoke(value);
    }

    private static GrpcChannel BuildChannel(string socketPath)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };

        // The authority is required by the Uri parser but never resolved — every
        // connection goes through ConnectCallback to the socket above.
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = handler,
        });
    }

    public void Dispose() => Reset();
}

public sealed class HelperUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);
