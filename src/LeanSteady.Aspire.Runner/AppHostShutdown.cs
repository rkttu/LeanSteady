using System.IO.Pipes;

// The AppHost requests graceful teardown before DCP stops its resource processes.
internal sealed class AppHostShutdown : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _observe;

    private AppHostShutdown(NamedPipeClientStream pipe, CancellationTokenSource shutdown)
    {
        _pipe = pipe;
        _observe = ObserveAsync(shutdown);
    }

    public static async Task<AppHostShutdown?> AttachAsync(CancellationTokenSource shutdown)
    {
        string? name = Environment.GetEnvironmentVariable("LEANSTEADY_ASPIRE_SHUTDOWN_PIPE");
        if (string.IsNullOrEmpty(name)) return null;

        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        connect.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
            byte[] accepted = new byte[1];
            await pipe.ReadExactlyAsync(accepted, connect.Token).ConfigureAwait(false);
            if (accepted[0] != 1) throw new IOException("The LeanSteady AppHost sent an invalid shutdown handshake.");
            return new AppHostShutdown(pipe, shutdown);
        }
        catch (OperationCanceledException exception) when (!shutdown.IsCancellationRequested)
        {
            pipe.Dispose();
            throw new TimeoutException("Timed out connecting to the LeanSteady AppHost shutdown channel.", exception);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private async Task ObserveAsync(CancellationTokenSource shutdown)
    {
        try
        {
            // One stop byte, or EOF when the AppHost has gone away, ends the session.
            await _pipe.ReadAsync(new byte[1], _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
            // The AppHost closed its side of the channel.
        }

        if (!_lifetime.IsCancellationRequested)
            shutdown.Cancel();
    }

    public async Task ConfirmShutdownAsync()
    {
        try
        {
            await _pipe.WriteAsync(new byte[] { 3 }).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The AppHost is already gone, and the guest has stopped locally.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        try
        {
            await _observe.ConfigureAwait(false);
        }
        finally
        {
            await _pipe.DisposeAsync().ConfigureAwait(false);
            _lifetime.Dispose();
        }
    }
}
