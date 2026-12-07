using System.Buffers.Binary;
using System.Text;

namespace Unkernel.Sdk;

// kwtty v1 over vsock, using the PIPES option from the pinned guest release.
internal static class GuestCommand
{
    private const byte Open = 1, Data = 2, Exit = 4, Error = 5, Eof = 7, Stderr = 8;
    private const byte Arg = 3, Cwd = 4, Pipes = 5;
    private const int HeaderSize = 4;
    private const byte Critical = 1;

    public static byte[] CreateOpen(string executable, IReadOnlyList<string>? arguments, string? workingDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        using var payload = new MemoryStream();
        Span<byte> versionAndSize = stackalloc byte[10];
        versionAndSize.Clear();
        versionAndSize[0] = 1;
        payload.Write(versionAndSize);
        WriteOption(Pipes, "", nameof(executable), required: true);
        WriteOption(Arg, executable, nameof(executable));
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

    public static async Task<int> RunAsync(GuestControl control, byte[] open, Stream? input, Stream? output,
        Stream? error, CancellationToken cancellationToken)
    {
        using var connection = control.Connect();
        await connection.Connected.WaitAsync(cancellationToken).ConfigureAwait(false);
        await connection.WriteAsync(open, cancellationToken).ConfigureAwait(false);
        byte[] header = new byte[HeaderSize];
        await connection.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        byte[] opened = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2))];
        await connection.ReadExactlyAsync(opened, cancellationToken).ConfigureAwait(false);
        if (header[0] == Error) throw RemoteError(opened);
        if (header[0] != Open || opened.Length != 14 || BinaryPrimitives.ReadUInt16LittleEndian(opened) != 1 ||
            (opened[2] & 1) == 0)
        {
            throw new IOException("The guest did not acknowledge kwtty v1 pipe mode.");
        }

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

    private static async Task SendInputAsync(VsockStream connection, Stream? input, CancellationToken cancellationToken)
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
        new($"Linux could not run the command: {Encoding.UTF8.GetString(payload)}");
}
