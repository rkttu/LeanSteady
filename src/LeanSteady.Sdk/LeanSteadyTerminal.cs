using System.Threading.Channels;

namespace LeanSteady.Sdk;

/// <summary>An interactive Linux shell connected through a guest pseudoterminal.</summary>
public sealed class LeanSteadyTerminal : IAsyncDisposable
{
    private readonly VsockStream _connection;
    private readonly CancellationTokenSource _closed;
    private readonly CancellationToken _lifetime;
    private readonly SemaphoreSlim _send = new(1);
    private int _disposed;

    internal LeanSteadyTerminal(VsockStream connection, Stream output, CancellationToken lifetime)
    {
        _connection = connection;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _lifetime = _closed.Token;
        Completion = ReadAsync(output);
    }

    /// <summary>Completes with the shell's exit code, or 128 plus the terminating signal number.</summary>
    public Task<int> Completion { get; }

    /// <summary>Sends input bytes to the shell's terminal.</summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default)
    {
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        await _send.WaitAsync(sending.Token).ConfigureAwait(false);
        try
        {
            while (!input.IsEmpty)
            {
                int length = Math.Min(4096, input.Length);
                await SendAsync(GuestCommand.TerminalInput(input.Span[..length]), sending.Token).ConfigureAwait(false);
                input = input[length..];
            }
        }
        finally
        {
            _send.Release();
        }
    }

    /// <summary>Changes the size of the guest pseudoterminal in character cells.</summary>
    public async ValueTask ResizeAsync(ushort columns, ushort rows, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(columns);
        ArgumentOutOfRangeException.ThrowIfZero(rows);
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        await _send.WaitAsync(sending.Token).ConfigureAwait(false);
        try
        {
            await SendAsync(GuestCommand.TerminalSize(columns, rows), sending.Token).ConfigureAwait(false);
        }
        finally
        {
            _send.Release();
        }
    }

    private async ValueTask SendAsync(byte[] frame, CancellationToken cancellationToken)
    {
        if (Completion.IsCompleted) throw new IOException("The guest terminal is closed.");
        try
        {
            await _connection.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex)
        {
            throw new IOException("The guest terminal is closed.", ex);
        }
    }

    private async Task<int> ReadAsync(Stream output)
    {
        using (_connection)
        {
            try
            {
                return await GuestCommand.ReadTerminalAsync(_connection, output, _lifetime).ConfigureAwait(false);
            }
            finally
            {
                _closed.Cancel();
            }
        }
    }

    /// <summary>Hangs up the shell and waits for the output pump to stop.</summary>
    public async ValueTask DisposeAsync()
    {
        bool ownsDisposal = Interlocked.Exchange(ref _disposed, 1) == 0;
        if (ownsDisposal) _closed.Cancel();
        try
        {
            await Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            if (ownsDisposal) _closed.Dispose();
        }
    }
}
