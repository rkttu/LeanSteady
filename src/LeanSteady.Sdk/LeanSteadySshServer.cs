namespace LeanSteady.Sdk;

/// <summary>An SSH and SFTP server reached through a TCP forward on the host loopback.</summary>
public sealed class LeanSteadySshServer : IAsyncDisposable
{
    private readonly LeanSteadyTcpForward _forward;
    private readonly Func<Task> _stop;
    private readonly object _gate = new();
    private Task? _disposal;

    internal LeanSteadySshServer(LeanSteadyTcpForward forward, string hostKey, Func<Task> stop)
    {
        _forward = forward;
        _stop = stop;
        HostPublicKey = hostKey;
    }

    /// <summary>The listening port on host address 127.0.0.1.</summary>
    public int HostPort => _forward.HostPort;

    /// <summary>The Linux account authorized to log in with the supplied public key.</summary>
    public string UserName => "root";

    /// <summary>The server's ephemeral OpenSSH public host key.</summary>
    public string HostPublicKey { get; }

    /// <summary>A known_hosts entry for strict verification of this server's identity.</summary>
    public string KnownHostsEntry => (HostPort == 22 ? "127.0.0.1" : $"[127.0.0.1]:{HostPort}") + $" {HostPublicKey}";

    /// <summary>Completes when the host listener and its relays stop.</summary>
    public Task Completion => _forward.Completion;

    /// <summary>Closes the forwarded port and stops the guest SSH listener.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask(_disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        try { await _forward.DisposeAsync().ConfigureAwait(false); }
        finally { await _stop().ConfigureAwait(false); }
    }
}
