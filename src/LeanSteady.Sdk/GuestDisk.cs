using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;
using Wasmtime;

namespace LeanSteady.Sdk;

/// <summary>Exposes a read-only disk image or rootfs archive as /dev/wda using unkernel's synchronous kwblk ABI.</summary>
internal sealed class GuestDisk : IDisposable
{
    private const string ImportPrefix = "wasm_driver_block_";
    private const int SectorSize = 512, MaxSegments = 128;
    private const int IoError = -5, NoDevice = -19, ReadOnlyFileSystem = -30, NotSupported = -95;
    private readonly SafeFileHandle _file;
    private readonly long _length;
    private readonly long _size;

    public GuestDisk(DebianRootfs rootfs)
    {
        _file = File.OpenHandle(rootfs.Archive?.ExpandedPath ?? rootfs.ImagePath, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        try
        {
            _length = RandomAccess.GetLength(_file);
            _size = _length;
            if (rootfs.Archive is not null)
            {
                // Tar streams, especially gzip, can end in the middle of a disk sector.
                _size = checked((_length + SectorSize - 1) / SectorSize * SectorSize);
                return;
            }
            // Both filesystems put their superblock at byte 1024. The base init looks for kwroot.
            Span<byte> superblock = stackalloc byte[136];
            if (_size % SectorSize != 0 || !ReadExactly(superblock, 1024) || !HasRootLabel(superblock))
            {
                throw new InvalidDataException($"'{rootfs.ImagePath}' must be a sector-aligned EROFS or ext4 image with the kwroot volume label.");
            }
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    private static bool HasRootLabel(ReadOnlySpan<byte> superblock)
    {
        ReadOnlySpan<byte> label = "kwroot\0\0\0\0\0\0\0\0\0\0"u8;
        return (BinaryPrimitives.ReadUInt32LittleEndian(superblock) == 0xe0f5e1e2 &&
                superblock.Slice(64, 16).SequenceEqual(label)) ||
            (BinaryPrimitives.ReadUInt16LittleEndian(superblock[56..]) == 0xef53 &&
                superblock.Slice(120, 16).SequenceEqual(label));
    }

    public static void Define(Linker linker, string module, Memory memory, GuestDisk? disk)
    {
        linker.DefineFunction(module, ImportPrefix + "info", (int device, long info) =>
        {
            if (disk is null || device != 0) return NoDevice;
            memory.WriteInt64(info, disk._size);
            memory.WriteInt32(info + 8, 1); // KWBLK_F_RO
            memory.WriteInt32(info + 12, SectorSize);
            return 0;
        });
        linker.DefineFunction(module, ImportPrefix + "submit", (long request) => disk?.Submit(memory, request) ?? NoDevice);
        // Synchronous requests finish in submit, with no interrupt or completion to reap.
        linker.DefineFunction(module, ImportPrefix + "reap", () => 0L);
    }

    private int Submit(Memory memory, long request)
    {
        if (memory.ReadInt32(request) != 0) return NoDevice;
        return memory.ReadInt32(request + 4) switch
        {
            0 => Read(memory, request),
            1 => ReadOnlyFileSystem,
            2 => 0, // no buffered writes to flush
            _ => NotSupported
        };
    }

    private int Read(Memory memory, long request)
    {
        long sector = memory.ReadInt64(request + 8);
        long bytes = memory.ReadInt64(request + 16);
        int segments = memory.ReadInt32(request + 24);
        if (sector < 0 || sector > _size / SectorSize || bytes < 0 || segments is < 0 or > MaxSegments)
            return IoError;

        long offset = sector * SectorSize;
        if (bytes > _size - offset) return IoError;

        // kwblk_req stores address/length pairs after its 32-byte header. Wasmtime bounds-checks the spans.
        long remaining = bytes;
        try
        {
            for (int i = 0; i < segments; i++)
            {
                long segment = request + 32 + i * 16;
                long address = memory.ReadInt64(segment);
                long length = memory.ReadInt64(segment + 8);
                if (length < 0 || length > remaining || length > int.MaxValue ||
                    !ReadSegment(memory.GetSpan(address, (int)length), offset)) return IoError;
                offset += length;
                remaining -= length;
            }
        }
        catch (IOException)
        {
            return IoError;
        }
        return remaining == 0 ? 0 : IoError;
    }

    private bool ReadSegment(Span<byte> destination, long offset)
    {
        int count = (int)Math.Clamp(_length - offset, 0, destination.Length);
        if (!ReadExactly(destination[..count], offset)) return false;
        destination[count..].Clear();
        return true;
    }

    private bool ReadExactly(Span<byte> destination, long offset)
    {
        while (!destination.IsEmpty)
        {
            int read = RandomAccess.Read(_file, destination, offset);
            if (read == 0) return false;
            destination = destination[read..];
            offset += read;
        }
        return true;
    }

    public void Dispose() => _file.Dispose();
}
