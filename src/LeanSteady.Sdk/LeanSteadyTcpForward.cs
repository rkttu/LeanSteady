using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace LeanSteady.Sdk;

/// <summary>A TCP listener on the host loopback that forwards connections to the guest loopback over vsock.</summary>
public sealed class LeanSteadyTcpForward : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly GuestControl _control;
    private readonly CancellationTokenSource _stop;
    private readonly Action<string>? _report;
    private readonly object _gate = new();
    private Task? _disposal;

    internal LeanSteadyTcpForward(GuestControl control, int guestPort, int hostPort, CancellationToken lifetime,
        Action<string>? report = null)
    {
        if (guestPort is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(guestPort));
        if (hostPort is < 0 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(hostPort));
        lifetime.ThrowIfCancellationRequested();
        _control = control;
        _report = report;
        _listener = new TcpListener(IPAddress.Loopback, hostPort);
        _listener.Start();
        HostPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        GuestPort = guestPort;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Completion = ListenAsync();
    }

    /// <summary>The listening port on host address 127.0.0.1.</summary>
    public int HostPort { get; }

    /// <summary>The target TCP port on guest address 127.0.0.1.</summary>
    public int GuestPort { get; }

    /// <summary>Completes when the listener and its connections stop.</summary>
    public Task Completion { get; }

    private async Task ListenAsync()
    {
        var connections = new HashSet<Task>();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                connections.RemoveWhere(task => task.IsCompletedSuccessfully);
                connections.Add(ForwardAsync(client));
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            _listener.Stop();
            _stop.Cancel();
            await Task.WhenAll(connections).ConfigureAwait(false);
        }
    }

    private async Task ForwardAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(12));
                using var guest = await GuestCommand.ConnectTcpAsync(_control, GuestPort, connectTimeout.Token)
                    .ConfigureAwait(false);
                using var relay = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var stream = client.GetStream();
                Task upload = RelayToGuestAsync(stream, guest, relay.Token);
                Task download = RelayToHostAsync(client.Client, stream, guest, relay.Token);
                try
                {
                    await (await Task.WhenAny(upload, download).ConfigureAwait(false)).ConfigureAwait(false);
                    await Task.WhenAll(upload, download).ConfigureAwait(false);
                }
                finally
                {
                    relay.Cancel();
                    try { await Task.WhenAll(upload, download).ConfigureAwait(false); }
                    catch { /* The relay above observes the first error. */ }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or
                ObjectDisposedException or ChannelClosedException)
            {
                if (!_stop.IsCancellationRequested)
                {
                    _report?.Invoke($"TCP forward {HostPort}:{GuestPort}: {ex.Message}");
                }
            }
        }
    }

    private static async Task RelayToGuestAsync(Stream host, VsockStream guest, CancellationToken cancellationToken)
    {
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task copy = CopyAsync(writing.Token);
        if (await Task.WhenAny(copy, guest.PeerReadClosed).ConfigureAwait(false) != copy)
        {
            writing.Cancel();
        }
        try { await copy.ConfigureAwait(false); }
        catch (OperationCanceledException) when (guest.PeerReadClosed.IsCompleted) { }
        catch (ChannelClosedException) when (guest.PeerReadClosed.IsCompleted) { }

        async Task CopyAsync(CancellationToken token)
        {
            byte[] bytes = new byte[16 * 1024];
            int count;
            while ((count = await host.ReadAsync(bytes, token).ConfigureAwait(false)) != 0)
            {
                await guest.WriteAsync(bytes.AsMemory(0, count).ToArray(), token).ConfigureAwait(false);
            }
            await guest.ShutdownWriteAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task RelayToHostAsync(Socket socket, Stream host, VsockStream guest, CancellationToken cancellationToken)
    {
        byte[] bytes = new byte[16 * 1024];
        int count;
        while ((count = await guest.ReadAsync(bytes, cancellationToken).ConfigureAwait(false)) != 0)
        {
            await host.WriteAsync(bytes.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
        socket.Shutdown(SocketShutdown.Send);
    }

    /// <summary>Stops accepting connections and closes any active TCP relays.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask(_disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        _stop.Cancel();
        try { await Completion.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
