using System.Globalization;
using System.Numerics;
using System.Text;

namespace LeanSteady.Sdk.Oci;

internal sealed record OciTarRecord(string Name, byte Type, string LinkName, long Mode, long Uid, long Gid,
    long ModifiedSeconds, long Size, long Offset);

// The BCL tar model exposes signed 32-bit ownership and conceals the raw PAX/GNU
// records. OCI needs unsigned Linux IDs, a metadata allocation limit, and strict
// end-of-archive validation. Read the headers directly without extracting files.
internal static class OciTar
{
    internal const byte RegularFile = (byte)'0';
    internal const byte HardLink = (byte)'1';
    internal const byte SymbolicLink = (byte)'2';
    internal const byte Directory = (byte)'5';

    private const int BlockSize = 512;
    private const int RecordSize = 20 * BlockSize;
    private const int MaximumExtendedHeaderSize = 1024 * 1024;
    private const byte GnuLongName = (byte)'L';
    private const byte GnuLongLink = (byte)'K';
    private const byte PaxLocal = (byte)'x';
    private const byte PaxGlobal = (byte)'g';
    private const byte SolarisExtended = (byte)'X';
    private static readonly byte[] Zeroes = new byte[RecordSize];

    // Latin-1 is a lossless byte mapping here. Linux paths are byte strings, and
    // UTF-8 decoding with replacement could make distinct members collide.
    private static readonly Encoding PathBytes = Encoding.Latin1;

    internal static IEnumerable<OciTarRecord> Read(FileStream stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte[BlockSize];
        var global = new Dictionary<string, string>(StringComparer.Ordinal);
        var local = new Dictionary<string, string>(StringComparer.Ordinal);
        string? longName = null;
        string? longLink = null;
        bool hasPendingHeader = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stream.ReadAtLeast(header, BlockSize, throwOnEndOfStream: false) != BlockSize)
                throw new InvalidDataException("Missing zero end-of-archive blocks.");
            if (header.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            {
                if (hasPendingHeader)
                    throw new InvalidDataException("Tar metadata has no following entry.");
                ReadEnd(stream, header, cancellationToken);
                yield break;
            }

            CheckHeaderChecksum(header);
            byte type = header[156];
            if (type == (byte)'S')
                throw new InvalidDataException("Unsupported sparse archive entry.");
            long storedSize = ReadNumber(header.AsSpan(124, 12));
            if (type is GnuLongName or GnuLongLink or PaxLocal or PaxGlobal or SolarisExtended)
            {
                if (storedSize is < 0 or > MaximumExtendedHeaderSize)
                    throw new InvalidDataException("Image contains an oversized or invalid tar metadata header.");
                long nextHeader = EndOfPayload(stream, storedSize);
                byte[] metadata = new byte[(int)storedSize];
                stream.ReadExactly(metadata);
                stream.Position = nextHeader;
                if (type == GnuLongName)
                    longName = ReadString(metadata);
                else if (type == GnuLongLink)
                    longLink = ReadString(metadata);
                else
                    ReadPax(metadata, type == PaxGlobal ? global : local, type == PaxGlobal);
                hasPendingHeader |= type != PaxGlobal;
                continue;
            }

            string? Value(string key)
            {
                if (local.TryGetValue(key, out string? value))
                    return value.Length == 0 ? null : value;
                return global.GetValueOrDefault(key);
            }

            string name = Value("path") ?? longName ?? ReadName(header);
            string link = Value("linkpath") ?? longLink ?? ReadString(header.AsSpan(157, 100));
            if (type == 0 && name.EndsWith('/'))
                type = Directory; // A V7 directory uses a trailing slash without a directory type flag.
            if (type is 0 or (byte)'7')
                type = RegularFile;
            if (type is not (RegularFile or Directory or HardLink or SymbolicLink))
                throw new InvalidDataException($"Unsupported archive entry type for '{name}'.");

            long size = Value("size") is string paxSize ? ParseDecimal(paxSize) : storedSize;
            if (size < 0 || (type != RegularFile && size != 0))
                throw new InvalidDataException($"Invalid entry size for '{name}'.");
            long uid = Value("uid") is string paxUid ? ParseDecimal(paxUid) : ReadNumber(header.AsSpan(108, 8));
            long gid = Value("gid") is string paxGid ? ParseDecimal(paxGid) : ReadNumber(header.AsSpan(116, 8));
            if (uid is < 0 or >= uint.MaxValue || gid is < 0 or >= uint.MaxValue)
                throw new InvalidDataException($"Invalid UID or GID for '{name}'.");
            long modified = Value("mtime") is string paxTime ? ParseTime(paxTime) : ReadNumber(header.AsSpan(136, 12));
            long mode = ReadNumber(header.AsSpan(100, 8)) & 4095;
            long offset = stream.Position;
            stream.Position = EndOfPayload(stream, size);

            local.Clear();
            longName = null;
            longLink = null;
            hasPendingHeader = false;
            yield return new OciTarRecord(name, type, type is HardLink or SymbolicLink ? link : "", mode, uid, gid,
                modified, size, offset);
        }
    }

    private static long EndOfPayload(FileStream stream, long size)
    {
        long available = stream.Length - stream.Position;
        if (size > available || Padding(size, BlockSize) > available - size)
            throw new InvalidDataException("Tar entry exceeds the remaining layer bytes.");
        return stream.Position + size + Padding(size, BlockSize);
    }

    private static void ReadEnd(FileStream stream, byte[] block, CancellationToken cancellationToken)
    {
        if (stream.ReadAtLeast(block, BlockSize, throwOnEndOfStream: false) != BlockSize ||
            block.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
            throw new InvalidDataException("Missing zero end-of-archive blocks.");
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.AsSpan(0, read).IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidDataException("Unexpected data after end-of-archive blocks.");
        }
    }

    private static void CheckHeaderChecksum(byte[] header)
    {
        long checksum = ReadNumber(header.AsSpan(148, 8));
        int unsigned = 0;
        int signed = 0;
        for (int index = 0; index < header.Length; index++)
        {
            byte value = index is >= 148 and < 156 ? (byte)' ' : header[index];
            unsigned += value;
            signed += unchecked((sbyte)value);
        }
        if (checksum != unsigned && checksum != signed)
            throw new InvalidDataException("Missing zero end-of-archive blocks or invalid tar header checksum.");
    }

    private static string ReadName(byte[] header)
    {
        string name = ReadString(header.AsSpan(0, 100));
        if (header.AsSpan(257, 6).SequenceEqual("ustar\0"u8))
        {
            string prefix = ReadString(header.AsSpan(345, 155));
            if (prefix.Length != 0)
                return prefix + "/" + name;
        }
        return name;
    }

    private static string ReadString(ReadOnlySpan<byte> bytes)
    {
        int terminator = bytes.IndexOf((byte)0);
        return PathBytes.GetString(terminator >= 0 ? bytes[..terminator] : bytes);
    }

    private static long ReadNumber(ReadOnlySpan<byte> field)
    {
        if ((field[0] & 0x80) != 0)
        {
            byte[] bytes = field.ToArray();
            bytes[0] &= 0x7f;
            BigInteger number = new(bytes, isUnsigned: true, isBigEndian: true);
            if ((bytes[0] & 0x40) != 0)
                number -= BigInteger.One << (field.Length * 8 - 1);
            if (number >= long.MinValue && number <= long.MaxValue)
                return (long)number;
            throw new InvalidDataException("Tar numeric field is outside the supported range.");
        }

        int terminator = field.IndexOf((byte)0);
        if (terminator >= 0)
            field = field[..terminator];
        field = field.Trim((byte)' ');
        long value = 0;
        foreach (byte digit in field)
        {
            int octal = digit - '0';
            if (octal is < 0 or > 7 || value > (long.MaxValue - octal) / 8)
                throw new InvalidDataException("Invalid tar octal field.");
            value = value * 8 + octal;
        }
        return value;
    }

    private static long ParseDecimal(string value) =>
        !value.Contains('\0') &&
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed)
            ? parsed
            : throw new InvalidDataException("Invalid PAX numeric field.");

    private static long ParseTime(string value)
    {
        if (value.Contains('\0') ||
            !decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsed) ||
            parsed < long.MinValue || parsed > long.MaxValue)
            throw new InvalidDataException("Invalid PAX modification time.");
        return (long)parsed;
    }

    private static void ReadPax(ReadOnlySpan<byte> data, Dictionary<string, string> values, bool global)
    {
        while (!data.IsEmpty)
        {
            int separator = data.IndexOf((byte)' ');
            if (separator <= 0 ||
                data[..separator].IndexOfAnyExceptInRange((byte)'0', (byte)'9') >= 0 ||
                !int.TryParse(data[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out int length) ||
                length < separator + 4 || length > data.Length || data[length - 1] != (byte)'\n')
                throw new InvalidDataException("Invalid PAX metadata record.");
            ReadOnlySpan<byte> keyValue = data[(separator + 1)..(length - 1)];
            int equals = keyValue.IndexOf((byte)'=');
            if (equals <= 0)
                throw new InvalidDataException("Invalid PAX metadata key.");
            ReadOnlySpan<byte> key = keyValue[..equals];
            if (key.IndexOfAny((byte)0, (byte)'\r', (byte)'\n') >= 0)
                throw new InvalidDataException("Invalid PAX metadata key.");
            if (key.StartsWith("GNU.sparse."u8) || key.SequenceEqual("SCHILY.realsize"u8) ||
                (key.SequenceEqual("SCHILY.filetype"u8) && keyValue[(equals + 1)..].SequenceEqual("sparse"u8)))
                throw new InvalidDataException("Unsupported sparse archive entry.");
            if (key.StartsWith("SCHILY.xattr."u8) || key.StartsWith("LIBARCHIVE.xattr."u8) ||
                key.StartsWith("SCHILY.acl."u8) || key.StartsWith("LIBARCHIVE.acl."u8))
                throw new InvalidDataException("Unsupported extended attributes or ACLs.");
            string? field = key switch
            {
                _ when key.SequenceEqual("path"u8) => "path",
                _ when key.SequenceEqual("linkpath"u8) => "linkpath",
                _ when key.SequenceEqual("size"u8) => "size",
                _ when key.SequenceEqual("uid"u8) => "uid",
                _ when key.SequenceEqual("gid"u8) => "gid",
                _ when key.SequenceEqual("mtime"u8) => "mtime",
                _ => null
            };
            if (field is not null)
            {
                ReadOnlySpan<byte> value = keyValue[(equals + 1)..];
                if (global && value.IsEmpty)
                    values.Remove(field);
                else
                    values[field] = PathBytes.GetString(value);
            }
            data = data[length..];
        }
    }

    internal static void WriteHeader(FileStream output, OciTarRecord entry)
    {
        string name = entry.Type == Directory ? entry.Name + "/" : entry.Name;
        if (entry.LinkName.Length > 100)
            WriteLongValue(output, entry.LinkName, GnuLongLink);
        if (name.Length > 100)
            WriteLongValue(output, name, GnuLongName);
        WriteRawHeader(output, name, entry.Type, entry.LinkName, entry.Mode, entry.Uid, entry.Gid, entry.ModifiedSeconds,
            entry.Size);
    }

    private static void WriteLongValue(FileStream output, string value, byte type)
    {
        int size = value.Length + 1;
        WriteRawHeader(output, "././@LongLink", type, "", 0, 0, 0, 0, size);
        byte[] payload = new byte[size];
        PathBytes.GetBytes(value, payload);
        output.Write(payload);
        WritePadding(output, size);
    }

    private static void WriteRawHeader(FileStream output, string name, byte type, string link, long mode, long uid,
        long gid, long modified, long size)
    {
        Span<byte> header = stackalloc byte[BlockSize];
        header.Clear();
        PathBytes.GetBytes(name.AsSpan(0, Math.Min(name.Length, 100)), header[..100]);
        WriteNumber(header.Slice(100, 8), mode);
        WriteNumber(header.Slice(108, 8), uid);
        WriteNumber(header.Slice(116, 8), gid);
        WriteNumber(header.Slice(124, 12), size);
        WriteNumber(header.Slice(136, 12), modified);
        header.Slice(148, 8).Fill((byte)' ');
        header[156] = type;
        PathBytes.GetBytes(link.AsSpan(0, Math.Min(link.Length, 100)), header.Slice(157, 100));
        "ustar  \0"u8.CopyTo(header[257..]);
        int checksum = 0;
        foreach (byte value in header)
            checksum += value;
        WriteNumber(header.Slice(148, 7), checksum);
        output.Write(header);
    }

    private static void WriteNumber(Span<byte> field, long value)
    {
        if (value >= 0 && value < (1L << (3 * (field.Length - 1))))
        {
            field[^1] = 0;
            for (int index = field.Length - 2; index >= 0; index--)
            {
                field[index] = (byte)('0' + (value & 7));
                value >>= 3;
            }
            return;
        }

        // GNU's base-256 representation handles Linux IDs above the octal field limit.
        bool negative = value < 0;
        for (int index = field.Length - 1; index > 0; index--)
        {
            field[index] = unchecked((byte)value);
            value >>= 8;
        }
        field[0] = negative ? (byte)0xff : (byte)0x80;
    }

    internal static void WritePadding(FileStream output, long size) => output.Write(Zeroes.AsSpan(0, Padding(size, BlockSize)));

    internal static void WriteEnd(FileStream output)
    {
        output.Write(Zeroes.AsSpan(0, 2 * BlockSize));
        output.Write(Zeroes.AsSpan(0, Padding(output.Position, RecordSize)));
    }

    private static int Padding(long length, int alignment) => (int)((alignment - length % alignment) % alignment);
}
