using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace LeanSteady.Sdk.Oci;

internal static class OciGzip
{
    private static readonly uint[] CrcTable = CreateCrcTable();

    internal static async Task<long> ExpandAsync(FileStream source, FileStream output, IncrementalHash checksum,
        long byteBudget, byte[] buffer, CancellationToken cancellationToken)
    {
        if (source.ReadByte() != 0x1f || source.ReadByte() != 0x8b)
            throw new InvalidDataException("Invalid gzip layer header.");
        source.Position = 0;

        // GZipStream can report EOF after a truncated footer. A final validation
        // member proves that it consumed every original member and its checksum.
        byte[] marker = RandomNumberGenerator.GetBytes(32);
        using var encoded = new MemoryStream();
        using (var encoder = new GZipStream(encoded, CompressionLevel.Fastest, leaveOpen: true))
            encoder.Write(marker);
        using var input = new GzipValidationInput(source, encoded.ToArray());
        long? size = await TryExpandAsync(input, output, checksum, byteBudget, buffer, marker, cancellationToken)
            .ConfigureAwait(false);
        if (size is long verifiedSize)
            return verifiedSize;

        // gzip readers may accept zero padding between or after members. The BCL
        // stops at that padding. Use exact member boundaries for this rare case.
        output.SetLength(0);
        output.Position = 0;
        checksum.GetHashAndReset();
        source.Position = 0;
        return await ExpandPaddedAsync(source, output, checksum, byteBudget, buffer, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long?> TryExpandAsync(GzipValidationInput input, FileStream output,
        IncrementalHash checksum, long byteBudget, byte[] buffer, byte[] marker, CancellationToken cancellationToken)
    {
        using var decoder = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        long size = 0;
        int retained = 0;
        while (true)
        {
            int count;
            try
            {
                count = await decoder.ReadAsync(buffer.AsMemory(retained), cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                return null;
            }
            if (count == 0)
                return input.ReadMarker && retained == marker.Length && buffer.AsSpan(0, retained).SequenceEqual(marker)
                    ? size
                    : null;
            int available = retained + count;
            retained = Math.Min(available, marker.Length);
            int write = available - retained;
            size += write;
            if (size > byteBudget)
                throw new InvalidDataException("Image exceeds the maximum expanded layer size.");
            if (write != 0)
            {
                checksum.AppendData(buffer.AsSpan(0, write));
                await output.WriteAsync(buffer.AsMemory(0, write), cancellationToken).ConfigureAwait(false);
                buffer.AsSpan(write, retained).CopyTo(buffer);
            }
        }
    }

    private static async Task<long> ExpandPaddedAsync(FileStream source, FileStream output, IncrementalHash checksum,
        long byteBudget, byte[] buffer, CancellationToken cancellationToken)
    {
        long size = 0;
        byte[] trailer = new byte[8];
        while (source.Position < source.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadMemberHeader(source, cancellationToken);
            long memberStart = source.Position;
            using var memberInput = new DeflateMemberInput(source);
            long memberSize = 0;
            uint crc = uint.MaxValue;
            using (var decoder = new DeflateStream(memberInput, CompressionMode.Decompress, leaveOpen: true))
            {
                int count;
                while ((count = await decoder.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    memberSize += count;
                    size += count;
                    if (size > byteBudget)
                        throw new InvalidDataException("Image exceeds the maximum expanded layer size.");
                    foreach (byte value in buffer.AsSpan(0, count))
                        crc = UpdateCrc(crc, value);
                    checksum.AppendData(buffer.AsSpan(0, count));
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                }
            }

            // DeflateStream may read past the footer and doesn't expose unused input.
            // Replay in blocks up to the final read, then consume only the remaining
            // deflate bytes. Never infer a boundary from a matching CRC in the data.
            source.Position = memberStart;
            using (var replay = new DeflateMemberInput(source, memberInput.LastReadStart))
            using (var decoder = new DeflateStream(replay, CompressionMode.Decompress, leaveOpen: true))
            {
                long remaining = memberSize;
                int count;
                while ((count = await decoder.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    remaining -= count;
                    if (remaining < 0)
                        throw new InvalidDataException("Inconsistent gzip member size.");
                }
                if (remaining != 0)
                    throw new InvalidDataException("Inconsistent gzip member size.");
            }

            source.ReadExactly(trailer);
            if (BinaryPrimitives.ReadUInt32LittleEndian(trailer) != ~crc ||
                BinaryPrimitives.ReadUInt32LittleEndian(trailer.AsSpan(4)) != memberSize)
                throw new InvalidDataException("Invalid gzip layer checksum or size.");
            int next;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                next = source.ReadByte();
            } while (next == 0);
            if (next >= 0)
                source.Position--;
        }
        return size;
    }

    private static void ReadMemberHeader(FileStream input, CancellationToken cancellationToken)
    {
        uint crc = uint.MaxValue;
        byte ReadByte()
        {
            cancellationToken.ThrowIfCancellationRequested();
            int value = input.ReadByte();
            if (value < 0)
                throw new InvalidDataException("Truncated gzip layer header.");
            crc = UpdateCrc(crc, (byte)value);
            return (byte)value;
        }

        if (ReadByte() != 0x1f || ReadByte() != 0x8b || ReadByte() != 8)
            throw new InvalidDataException("Invalid gzip layer header.");
        int flags = ReadByte();
        if ((flags & 0xe0) != 0)
            throw new InvalidDataException("Unsupported gzip layer flags.");
        for (int index = 0; index < 6; index++)
            ReadByte();
        if ((flags & 4) != 0)
        {
            int extraBytes = ReadByte() | (ReadByte() << 8);
            for (int index = 0; index < extraBytes; index++)
                ReadByte();
        }
        if ((flags & 8) != 0)
            while (ReadByte() != 0) { }
        if ((flags & 16) != 0)
            while (ReadByte() != 0) { }
        if ((flags & 2) != 0)
        {
            Span<byte> checksum = stackalloc byte[2];
            input.ReadExactly(checksum);
            if (BinaryPrimitives.ReadUInt16LittleEndian(checksum) != (ushort)~crc)
                throw new InvalidDataException("Invalid gzip layer header checksum.");
        }
    }

    private static uint UpdateCrc(uint crc, byte value) => CrcTable[(byte)(crc ^ value)] ^ (crc >> 8);

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint value = 0; value < table.Length; value++)
        {
            uint crc = value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320U : crc >> 1;
            table[value] = crc;
        }
        return table;
    }

    private abstract class ReadOnlyInput : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));
    }

    private sealed class GzipValidationInput(FileStream source, byte[] marker) : ReadOnlyInput
    {
        private int markerOffset;
        internal bool ReadMarker => markerOffset == marker.Length;

        public override int Read(Span<byte> buffer)
        {
            int count = source.Read(buffer);
            return count > 0 ? count : ReadTrailingMember(buffer);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return count > 0 ? count : ReadTrailingMember(buffer.Span);
        }

        private int ReadTrailingMember(Span<byte> buffer)
        {
            int count = Math.Min(marker.Length - markerOffset, buffer.Length);
            marker.AsSpan(markerOffset, count).CopyTo(buffer);
            markerOffset += count;
            return count;
        }
    }

    private sealed class DeflateMemberInput(FileStream source, long? preciseFrom = null) : ReadOnlyInput
    {
        internal long LastReadStart { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
                return 0;
            LastReadStart = source.Position;
            // Bound the exact-read tail to one block, regardless of member size.
            long limit = preciseFrom is long start ? Math.Max(1, start - LastReadStart) : 1024;
            int count = source.Read(buffer[..(int)Math.Min(limit, buffer.Length)]);
            if (count == 0)
                throw new InvalidDataException("Truncated gzip layer member.");
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }
}
