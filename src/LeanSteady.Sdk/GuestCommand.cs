using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;

namespace LeanSteady.Sdk;

// kwtty v1 over vsock from the pinned guest release.
internal static class GuestCommand
{
    private const byte Open = 1, Data = 2, Resize = 3, Exit = 4, Error = 5, Signal = 6, Eof = 7, Stderr = 8;
    private const byte Term = 1, Arg = 3, Cwd = 4, Pipes = 5, Connect = 6;
    private const int HeaderSize = 4;
    private const byte Critical = 1;

    public static byte[] CreateOpen(string executable, IReadOnlyList<string>? arguments, string? workingDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        return CreateProgramOpen(executable, arguments, workingDirectory, columns: 0, rows: 0);
    }

    private static byte[] CreateProgramOpen(string? executable, IReadOnlyList<string>? arguments,
        string? workingDirectory, ushort columns, ushort rows)
    {
        using var payload = new MemoryStream();
        Span<byte> versionAndSize = stackalloc byte[10];
        versionAndSize.Clear();
        versionAndSize[0] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(versionAndSize[2..], rows);
        BinaryPrimitives.WriteUInt16LittleEndian(versionAndSize[4..], columns);
        payload.Write(versionAndSize);
        if (columns == 0) WriteOption(Pipes, "", nameof(executable), required: true);
        else WriteOption(Term, "xterm-256color", nameof(executable));
        if (executable is not null) WriteOption(Arg, executable, nameof(executable));
        if (arguments is not null)
        {
            foreach (string argument in arguments) WriteOption(Arg, argument, nameof(arguments));
        }
        if (workingDirectory is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(workingDirectory);
            WriteOption(Cwd, workingDirectory, nameof(workingDirectory));
        }
        return Frame(Open, payload.GetBuffer().AsSpan(0, (int)payload.Length));

        void WriteOption(byte tag, string value, string parameter, bool required = false)
        {
            if (value is null || value.Contains('\0'))
            {
                throw new ArgumentException("Command arguments must be strings without NUL.", parameter);
            }
            int size = Encoding.UTF8.GetByteCount(value);
            if (payload.Length + 3L + size > ushort.MaxValue)
            {
                throw new ArgumentException("The command exceeds the kwtty request limit of 65535 bytes.", parameter);
            }
            payload.WriteByte((byte)(tag | (required ? 0x80 : 0)));
            payload.WriteByte((byte)size);
            payload.WriteByte((byte)(size >> 8));
            payload.Write(Encoding.UTF8.GetBytes(value));
        }
    }

    public static Task<VsockStream> OpenTerminalAsync(GuestControl control, ushort columns, ushort rows,
        CancellationToken cancellationToken) =>
        OpenAsync(control, CreateProgramOpen(null, null, null, columns, rows), features: 0, cancellationToken);

    public static Task<int> ReadTerminalAsync(VsockStream connection, Stream output, CancellationToken cancellationToken) =>
        ReadOutputAsync(connection, new byte[HeaderSize], output, null, cancellationToken);

    public static byte[] TerminalInput(ReadOnlySpan<byte> bytes) => Frame(Data, bytes);

    public static byte[] TerminalSize(ushort columns, ushort rows)
    {
        Span<byte> size = stackalloc byte[8];
        size.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(size, rows);
        BinaryPrimitives.WriteUInt16LittleEndian(size[2..], columns);
        return Frame(Resize, size);
    }

    public static async Task<int> RunAsync(GuestControl control, byte[] open, Stream? input, Stream? output,
        Stream? error, CancellationToken cancellationToken)
    {
        using var connection = await OpenAsync(control, open, features: 1, cancellationToken).ConfigureAwait(false);
        byte[] header = new byte[HeaderSize];

        using var piping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task writing = SendInputAsync(connection, input, piping.Token);
        Task<int> reading = ReadOutputAsync(connection, header, output, error, piping.Token);
        try
        {
            if (await Task.WhenAny(reading, writing).ConfigureAwait(false) == writing)
            {
                await writing.ConfigureAwait(false);
            }
            return await reading.ConfigureAwait(false);
        }
        finally
        {
            piping.Cancel();
            try
            {
                await Task.WhenAll(reading, writing).ConfigureAwait(false);
            }
            catch
            {
                // Preserve the result or exception of the operation that finished first.
            }
        }
    }

    public static Task<VsockStream> ConnectTcpAsync(GuestControl control, int port, CancellationToken cancellationToken)
    {
        Span<byte> payload = stackalloc byte[15];
        payload.Clear();
        payload[0] = 1;
        payload[10] = Connect | 0x80;
        payload[11] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(payload[13..], checked((ushort)port));
        return OpenAsync(control, Frame(Open, payload), features: 2, cancellationToken);
    }

    public static async Task<int> RunOciProcessAsync(GuestControl control, byte[] open, string stopSignal,
        Stream? output, Stream? error, CancellationToken lifetime, CancellationToken stop)
    {
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(lifetime, stop);
        using var connection = await OpenAsync(control, open, features: 1, opening.Token).ConfigureAwait(false);
        await SendInputAsync(connection, input: null, opening.Token).ConfigureAwait(false);

        using var running = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(running.Token, stop);
        var stopRequested = Task.Delay(Timeout.InfiniteTimeSpan, stopping.Token);
        var reading = ReadOutputAsync(connection, new byte[HeaderSize], output, error, running.Token);
        try
        {
            if (await Task.WhenAny(reading, stopRequested).ConfigureAwait(false) == stopRequested && stop.IsCancellationRequested)
            {
                running.CancelAfter(TimeSpan.FromSeconds(5));
                await connection.WriteAsync(Frame(Signal, Encoding.ASCII.GetBytes(stopSignal)), running.Token)
                    .ConfigureAwait(false);
            }
            int exitCode = await reading.ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            return exitCode;
        }
        catch (Exception ex) when (stop.IsCancellationRequested &&
            ex is IOException or ChannelClosedException or OperationCanceledException)
        {
            throw new OperationCanceledException("The OCI guest was canceled.", ex, stop);
        }
        finally
        {
            running.Cancel();
            try { await reading.ConfigureAwait(false); }
            catch { /* Preserve the outcome above. */ }
        }
    }

    private static async Task<VsockStream> OpenAsync(GuestControl control, byte[] request, byte features,
        CancellationToken cancellationToken)
    {
        var connection = control.Connect();
        try
        {
            await connection.Connected.WaitAsync(cancellationToken).ConfigureAwait(false);
            await connection.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            byte[] header = new byte[HeaderSize];
            await connection.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            byte[] reply = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2))];
            await connection.ReadExactlyAsync(reply, cancellationToken).ConfigureAwait(false);
            if (header[0] == Error) throw RemoteError(reply);
            if (header[0] != Open || reply.Length != 14 || BinaryPrimitives.ReadUInt16LittleEndian(reply) != 1 ||
                (reply[2] & features) != features)
            {
                throw new IOException("The guest did not acknowledge the requested kwtty v1 mode.");
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static async Task SendInputAsync(VsockStream connection, Stream? input, CancellationToken cancellationToken)
    {
        try
        {
            if (input is not null)
            {
                byte[] buffer = new byte[16 * 1024];
                int count;
                while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await connection.WriteAsync(Frame(Data, buffer.AsSpan(0, count)), cancellationToken).ConfigureAwait(false);
                }
            }
            await connection.WriteAsync(Frame(Eof, []), cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException) when (connection.PeerReadClosed.IsCompleted) { }
    }

    private static async Task<int> ReadOutputAsync(VsockStream connection, byte[] header, Stream? output, Stream? error,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[ushort.MaxValue];
        while (true)
        {
            await connection.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2));
            var payload = buffer.AsMemory(0, length);
            await connection.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            switch (header[0])
            {
                case Data:
                case Stderr:
                    Stream? destination = header[0] == Data ? output : error;
                    if (destination is not null)
                    {
                        await destination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                    }
                    break;
                case Exit when length == 3 && buffer[0] <= 1:
                    return buffer[0] == 0 ? buffer[1] : 128 + buffer[1];
                case Error:
                    throw RemoteError(payload.Span);
                case Open or Exit:
                case var _ when (header[1] & Critical) != 0:
                    throw new IOException("The guest sent an invalid kwtty frame.");
            }
        }
    }

    private static byte[] Frame(byte type, ReadOnlySpan<byte> payload)
    {
        byte[] result = new byte[HeaderSize + payload.Length];
        result[0] = type;
        result[1] = Critical;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(2), (ushort)payload.Length);
        payload.CopyTo(result.AsSpan(HeaderSize));
        return result;
    }

    private static IOException RemoteError(ReadOnlySpan<byte> payload) =>
        new($"kwtty: {Encoding.UTF8.GetString(payload)}");
}
