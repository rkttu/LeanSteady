using System.Collections.Concurrent;
using System.Threading.Channels;
using Wasmtime;

namespace Unkernel.Sdk;

internal sealed class GuestControl : IDisposable
{
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private bool _disposed;

    public ConcurrentQueue<VsockStream> Connections { get; } = new();

    public VsockStream Connect()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var stream = new VsockStream(Wake);
            Connections.Enqueue(stream);
            _wake.Set();
            return stream;
        }
    }

    public void Wake()
    {
        lock (_gate)
        {
            if (!_disposed) _wake.Set();
        }
    }

    public void Define(Linker linker, Memory memory, GuestVsock vsock)
    {
        linker.AllowShadowing = true;
        linker.DefineFunction<int, int, int, int, int>("wasi_snapshot_preview1", "poll_oneoff", Poll);
        linker.DefineFunction("wasi_snapshot_preview1", "sched_yield", () =>
        {
            vsock.Pump();
            Thread.Yield();
            return 0;
        });
        linker.AllowShadowing = false;

        int Poll(int input, int output, int count, int result)
        {
            // unkernel's WASI idle poll uses stdin and a relative monotonic clock.
            // It accepts zero events when a host device interrupt wakes the guest.
            const int SubscriptionSize = 48;
            const byte Clock = 0, Read = 1;
            if (count is < 1 or > 2) return 28; // EINVAL
            long timeoutNs = long.MaxValue;
            memory.WriteInt32((uint)result, 0);
            for (int i = 0; i < count; i++)
            {
                long address = (uint)input + (long)i * SubscriptionSize;
                byte type = memory.ReadByte(address + 8);
                if (type == Read && memory.ReadInt32(address + 16) == 0)
                {
                    var error = memory.GetSpan((uint)output, 32);
                    error.Clear();
                    memory.GetSpan(address, 8).CopyTo(error);
                    error[8] = 8; // EBADF. The SDK has no Linux serial input.
                    error[10] = Read;
                    memory.WriteInt32((uint)result, 1);
                    timeoutNs = 0;
                }
                else if (type == Clock)
                {
                    timeoutNs = Math.Min(timeoutNs, Math.Max(0, memory.ReadInt64(address + 24)));
                }
                else
                {
                    return 28;
                }
            }
            vsock.Pump();
            if (timeoutNs >= 1_000_000 && vsock.ReadLength() == 0)
            {
                _wake.WaitOne((int)Math.Min(timeoutNs / 1_000_000, 1000));
                vsock.Pump();
            }
            return 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _wake.Dispose();
            while (Connections.TryDequeue(out var connection))
            {
                connection.RemoteClosed(new IOException("The Linux guest stopped."));
            }
        }
    }
}

internal sealed class VsockStream(Action wake) : IDisposable
{
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(4) { SingleReader = true, SingleWriter = true });
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[] _current = [];
    private int _offset;
    private int _consumed;
    private int _closed;

    public Task Connected => _connected.Task;
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public uint Consumed => unchecked((uint)Volatile.Read(ref _consumed));

    public void Opened() => _connected.TrySetResult();
    public void Receive(byte[] bytes) => _incoming.Writer.TryWrite(bytes);
    public bool TryReadOutgoing(out byte[]? bytes) => _outgoing.Reader.TryRead(out bytes);

    public void RemoteClosed(IOException error)
    {
        _connected.TrySetException(error);
        _incoming.Writer.TryComplete(error);
    }

    public async ValueTask WriteAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        await _outgoing.Writer.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        wake();
    }

    public async ValueTask ReadExactlyAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        while (!destination.IsEmpty)
        {
            if (_offset == _current.Length)
            {
                _current = await _incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                _offset = 0;
            }
            int count = Math.Min(destination.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(destination);
            _offset += count;
            destination = destination[count..];
            Interlocked.Add(ref _consumed, count);
            wake();
        }
    }

    public void Dispose()
    {
        Volatile.Write(ref _closed, 1);
        wake();
    }
}

internal sealed class GuestConnectionRefusedException() : IOException("The guest's kwtty service is not listening yet.");
