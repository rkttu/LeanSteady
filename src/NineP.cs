using System.Buffers.Binary;
using System.Text;

internal sealed class NineP(IReadOnlyDictionary<string, DirectoryExport> exports) : IDisposable
{
    private const int HeaderSize = 7;
    private const int MaxMessage = 64 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly Dictionary<uint, Fid> _fids = new();
    private readonly byte[] _request = new byte[MaxMessage];
    private int _used, _messageSize = MaxMessage;
    private DirectoryExport? _export;
    private DirectoryExport Attached => _export ?? throw new NinePException(9); // EBADF
    private HostDirectory Directory => Attached.Directory;

    public bool Receive(ReadOnlySpan<byte> bytes, Func<byte[], bool> reply)
    {
        while (!bytes.IsEmpty)
        {
            CopyUntil(4, ref bytes);
            if (_used < 4) return true;

            int size = BinaryPrimitives.ReadInt32LittleEndian(_request);
            if (size < HeaderSize || size > _messageSize) return false;
            CopyUntil(size, ref bytes);
            if (_used < size) return true;

            if (!reply(Handle(size))) return false;
            _used = 0;
        }
        return true;
    }

    private void CopyUntil(int size, ref ReadOnlySpan<byte> bytes)
    {
        int count = Math.Min(Math.Max(0, size - _used), bytes.Length);
        bytes[..count].CopyTo(_request.AsSpan(_used));
        _used += count;
        bytes = bytes[count..];
    }

    private byte[] Handle(int size)
    {
        var type = (Request)_request[4];
        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(_request.AsSpan(5));
        using var input = new BinaryReader(new MemoryStream(_request, HeaderSize, size - HeaderSize, writable: false));
        using var buffer = new MemoryStream();
        using var output = new BinaryWriter(buffer);
        buffer.SetLength(HeaderSize);
        buffer.Position = HeaderSize;
        byte response = (byte)(type + 1);
        try
        {
            Dispatch(type, input, output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
        {
            response = 7; // Rlerror
            buffer.SetLength(HeaderSize);
            buffer.Position = HeaderSize;
            output.Write(ex switch
            {
                NinePException error => error.Errno,
                FileNotFoundException or DirectoryNotFoundException => 2u, // ENOENT
                UnauthorizedAccessException => 13u, // EACCES
                EndOfStreamException or ArgumentException or OverflowException => 22u, // EINVAL
                NotSupportedException => 95u, // EOPNOTSUPP
                _ => 5u // EIO
            });
        }

        int length = (int)buffer.Position;
        var data = buffer.GetBuffer().AsSpan(0, length);
        BinaryPrimitives.WriteInt32LittleEndian(data, length);
        data[4] = response;
        BinaryPrimitives.WriteUInt16LittleEndian(data[5..], tag);
        return data.ToArray();
    }

    private void Dispatch(Request type, BinaryReader input, BinaryWriter output)
    {
        switch (type)
        {
            case Request.Version:
                Dispose();
                _messageSize = (int)Math.Min((uint)MaxMessage, input.ReadUInt32());
                if (_messageSize < 256) { _messageSize = MaxMessage; throw new NinePException(22); }
                output.Write(_messageSize);
                WriteText(output, ReadText(input) == "9P2000.L" ? "9P2000.L" : "unknown");
                break;
            case Request.Attach:
                uint id = input.ReadUInt32();
                input.ReadUInt32(); // afid
                ReadText(input); // uname
                if (!exports.TryGetValue(ReadText(input), out var export) ||
                    (_export is not null && !ReferenceEquals(_export, export)))
                {
                    throw new NinePException(2); // ENOENT
                }
                var root = export.Directory.Stat("");
                AddFid(id, new Fid(""));
                _export = export;
                WriteQid(output, root);
                break;
            case Request.Walk:
                Walk(input, output);
                break;
            case Request.Open:
            case Request.Create:
                Open(type == Request.Create, input, output);
                break;
            case Request.GetAttributes:
                WriteAttributes(output, Directory.Stat(Find(input).Relative));
                break;
            case Request.SetAttributes:
                SetAttributes(input);
                break;
            case Request.ReadDirectory:
                ReadDirectory(input, output);
                break;
            case Request.Read:
                Read(input, output);
                break;
            case Request.Write:
                Write(input, output);
                break;
            case Request.MakeDirectory:
                RequireWritable();
                string child = HostDirectory.Child(Find(input).Relative, ReadText(input));
                Directory.CreateDirectory(child);
                WriteQid(output, Directory.Stat(child));
                break;
            case Request.Unlink:
                RequireWritable();
                Directory.Remove(HostDirectory.Child(Find(input).Relative, ReadText(input)), (input.ReadUInt32() & 0x200) != 0);
                break;
            case Request.Remove:
            case Request.Clunk:
                uint fidNumber = input.ReadUInt32();
                var fid = Find(fidNumber);
                _fids.Remove(fidNumber);
                fid.File?.Dispose();
                if (type == Request.Remove)
                {
                    // Tremove releases the fid even if the removal fails.
                    RequireWritable();
                    Directory.Remove(fid.Relative, Directory.Stat(fid.Relative).Directory);
                }
                break;
            case Request.Sync:
                Find(input).File?.Flush(flushToDisk: true);
                break;
            case Request.Flush:
                // Requests run to completion synchronously on the kernel thread.
                break;
            default:
                throw new NinePException(95);
        }
    }

    private void Walk(BinaryReader input, BinaryWriter output)
    {
        uint from = input.ReadUInt32(), to = input.ReadUInt32();
        ushort count = input.ReadUInt16();
        if (count > 16) throw new NinePException(22);
        string relative = Find(from).Relative;
        var entries = new List<HostDirectory.Entry>(count);
        for (int i = 0; i < count; i++)
        {
            try
            {
                if (!Directory.Stat(relative).Directory) throw new NinePException(20);
                string name = ReadText(input);
                string next = name switch { "." => relative, ".." => HostDirectory.Parent(relative), _ => HostDirectory.Child(relative, name) };
                entries.Add(Directory.Stat(next));
                relative = next;
            }
            catch (Exception ex) when (i != 0 && ex is (IOException or UnauthorizedAccessException))
            {
                break; // A partial walk reports its successful steps, without installing the new fid.
            }
        }

        if (entries.Count == count)
        {
            if (from == to && _fids.Remove(from, out var old)) old.File?.Dispose();
            AddFid(to, new Fid(relative));
        }
        output.Write((ushort)entries.Count);
        foreach (var entry in entries) WriteQid(output, entry);
    }

    private void Open(bool create, BinaryReader input, BinaryWriter output)
    {
        Fid fid = Find(input);
        if (fid.File is not null) throw new NinePException(16);
        string relative = create ? HostDirectory.Child(fid.Relative, ReadText(input)) : fid.Relative;
        uint flags = input.ReadUInt32();
        if (create || HostDirectory.OpensForWrite(flags)) RequireWritable();
        if (create || !Directory.Stat(relative).Directory)
        {
            fid.File = Directory.Open(relative, flags, create);
            fid.Append = HostDirectory.IsAppend(flags);
            fid.Relative = relative;
        }
        WriteQid(output, Directory.Stat(relative));
        output.Write((uint)(_messageSize - 24)); // Leave room for a read/write request header.
    }

    private static void WriteAttributes(BinaryWriter output, HostDirectory.Entry entry)
    {
        output.Write(0x7ffUL); // P9_STATS_BASIC
        WriteQid(output, entry);
        output.Write(entry.Directory ? 0x41edu : 0x81a4u); // S_IFDIR|0755, S_IFREG|0644
        output.Write(0u); // uid
        output.Write(0u); // gid
        output.Write(entry.Directory ? 2UL : 1UL); // nlink
        output.Write(0UL); // rdev
        output.Write(entry.Size);
        output.Write(4096UL);
        output.Write((entry.Size + 511) / 512);
        WriteTime(output, entry.Access);
        WriteTime(output, entry.Modified);
        WriteTime(output, entry.Modified);
        for (int i = 0; i < 4; i++) output.Write(0UL); // btime, generation, data_version
    }

    private void SetAttributes(BinaryReader input)
    {
        RequireWritable();
        Fid fid = Find(input);
        uint mask = input.ReadUInt32();
        input.ReadUInt32(); // mode
        input.ReadUInt32(); // uid
        input.ReadUInt32(); // gid
        long length = input.ReadInt64();
        long accessSeconds = input.ReadInt64(), accessNs = input.ReadInt64();
        long modifiedSeconds = input.ReadInt64(), modifiedNs = input.ReadInt64();
        if ((mask & 7) != 0) throw new NinePException(95);
        DateTime? access = (mask & 16) == 0 ? null : GetTime((mask & 128) != 0, accessSeconds, accessNs);
        DateTime? modified = (mask & 32) == 0 ? null : GetTime((mask & 256) != 0, modifiedSeconds, modifiedNs);
        Directory.SetAttributes(fid.Relative, fid.File, mask, length, access, modified);
    }

    private void ReadDirectory(BinaryReader input, BinaryWriter output)
    {
        Fid fid = Find(input);
        long offset = input.ReadInt64();
        int max = ReadCount(input);
        if (offset < 0) throw new NinePException(22);
        if (offset == 0 || fid.Names is null) fid.Names = Directory.List(fid.Relative);
        long lengthPosition = output.BaseStream.Position;
        output.Write(0u);
        long start = output.BaseStream.Position;
        for (long i = offset; i < fid.Names.Length; i++)
        {
            string name = fid.Names[i];
            if (output.BaseStream.Position - start + 24 + Utf8.GetByteCount(name) > max) break;
            string relative = name switch { "." => fid.Relative, ".." => HostDirectory.Parent(fid.Relative), _ => HostDirectory.Child(fid.Relative, name) };
            HostDirectory.Entry entry;
            try { entry = Directory.Stat(relative); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            WriteQid(output, entry);
            output.Write((ulong)i + 1);
            output.Write(entry.Directory ? (byte)4 : (byte)8);
            WriteText(output, name);
        }
        StampCount(output, lengthPosition, start);
    }

    private void Read(BinaryReader input, BinaryWriter output)
    {
        FileStream file = Find(input).File ?? throw new NinePException(9);
        if (!file.CanRead) throw new NinePException(9);
        file.Position = input.ReadInt64();
        byte[] data = new byte[ReadCount(input)];
        int count = file.Read(data);
        output.Write(count);
        output.Write(data.AsSpan(0, count));
    }

    private void Write(BinaryReader input, BinaryWriter output)
    {
        RequireWritable();
        Fid fid = Find(input);
        FileStream file = fid.File is { CanWrite: true } writable ? writable : throw new NinePException(9);
        long position = input.ReadInt64();
        uint count = input.ReadUInt32();
        if (count > input.BaseStream.Length - input.BaseStream.Position) throw new NinePException(22);
        file.Position = fid.Append ? file.Length : position;
        file.Write(input.ReadBytes((int)count));
        output.Write(count);
    }

    private int ReadCount(BinaryReader input) => (int)Math.Min(input.ReadUInt32(), (uint)(_messageSize - HeaderSize - 4));

    private void RequireWritable()
    {
        if (Attached.ReadOnly) throw new NinePException(30); // EROFS
    }
    private Fid Find(BinaryReader input) => Find(input.ReadUInt32());
    private Fid Find(uint number) => _fids.TryGetValue(number, out var fid) ? fid : throw new NinePException(9);

    private void AddFid(uint number, Fid fid)
    {
        if (_fids.Count >= 4096 || !_fids.TryAdd(number, fid)) throw new NinePException(24); // EMFILE
    }

    private static DateTime GetTime(bool explicitTime, long seconds, long ns) => explicitTime
        ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.AddTicks(ns / 100) : DateTime.UtcNow;

    private static void WriteTime(BinaryWriter output, DateTime time)
    {
        long ticks = (time - DateTime.UnixEpoch).Ticks;
        long seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long remainingTicks);
        if (remainingTicks < 0)
        {
            seconds--;
            remainingTicks += TimeSpan.TicksPerSecond;
        }
        output.Write(seconds);
        output.Write(remainingTicks * 100);
    }

    private static string ReadText(BinaryReader input)
    {
        int size = input.ReadUInt16();
        byte[] bytes = input.ReadBytes(size);
        if (bytes.Length != size) throw new EndOfStreamException();
        return Utf8.GetString(bytes);
    }

    private static void WriteText(BinaryWriter output, string text)
    {
        byte[] bytes = Utf8.GetBytes(text);
        output.Write(checked((ushort)bytes.Length));
        output.Write(bytes);
    }

    private static void WriteQid(BinaryWriter output, HostDirectory.Entry entry)
    {
        output.Write(entry.Directory ? (byte)0x80 : (byte)0);
        output.Write(0u); // qid version
        output.Write(entry.Inode);
    }

    private static void StampCount(BinaryWriter output, long position, long start)
    {
        long end = output.BaseStream.Position;
        output.BaseStream.Position = position;
        output.Write((uint)(end - start));
        output.BaseStream.Position = end;
    }

    public void Dispose()
    {
        foreach (var fid in _fids.Values) fid.File?.Dispose();
        _fids.Clear();
        _export = null;
    }

    private sealed class Fid(string relative)
    {
        public string Relative = relative;
        public FileStream? File;
        public string[]? Names;
        public bool Append;
    }

    private enum Request : byte
    {
        Open = 12, Create = 14, GetAttributes = 24, SetAttributes = 26, ReadDirectory = 40,
        Sync = 50, MakeDirectory = 72, Unlink = 76, Version = 100, Attach = 104, Flush = 108,
        Walk = 110, Read = 116, Write = 118, Clunk = 120, Remove = 122
    }
}
