using System.Runtime.InteropServices;

internal sealed class HostDirectory
{
    private const uint WriteOnly = 1, ReadWrite = 2, Exclusive = 0x80, Truncate = 0x200, Append = 0x400;
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();
    private readonly Dictionary<string, ulong> _inodes = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string _root;
    private ulong _nextInode = 1;

    public HostDirectory(string root)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!GetSafeAttributes(_root).HasFlag(FileAttributes.Directory))
        {
            throw new IOException($"The mount source is not a directory: {_root}");
        }
    }

    public static string Parent(string relative) => relative.Length == 0 ? "" : Path.GetDirectoryName(relative) ?? "";

    public static string Child(string relative, string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(InvalidNameChars) >= 0)
        {
            throw new NinePException(22); // EINVAL
        }

        if (OperatingSystem.IsWindows())
        {
            string stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
            bool numberedDevice = stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]);
            if (name.EndsWith('.') || name.EndsWith(' ') || numberedDevice || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            {
                throw new NinePException(22);
            }
        }

        return Path.Combine(relative, name);
    }

    public Entry Stat(string relative)
    {
        string path = Resolve(relative);
        bool directory = GetSafeAttributes(path).HasFlag(FileAttributes.Directory);
        FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
        long length = info is FileInfo file ? file.Length : 0;
        if (!_inodes.TryGetValue(relative, out ulong inode))
        {
            inode = _nextInode++;
            _inodes.Add(relative, inode);
        }

        return new Entry(directory, inode, length, info.LastAccessTimeUtc, info.LastWriteTimeUtc);
    }

    public string[] List(string relative)
    {
        string path = Resolve(relative);
        return new DirectoryInfo(path).EnumerateFileSystemInfos()
            .Where(entry => IsShareable(entry.FullName, entry.Attributes))
            .Select(entry => entry.Name)
            .Order(StringComparer.Ordinal)
            .Prepend("..").Prepend(".").ToArray();
    }

    public FileStream Open(string relative, uint flags, bool create)
    {
        string path = Resolve(relative, mayCreate: create);
        FileAccess access = (flags & 3) switch
        {
            0 => FileAccess.Read,
            WriteOnly => FileAccess.Write,
            ReadWrite => FileAccess.ReadWrite,
            _ => throw new NinePException(22)
        };
        var mode = FileMode.Open;
        if (create)
        {
            mode = (flags & Exclusive) != 0 ? FileMode.CreateNew : FileMode.OpenOrCreate;
            if (mode == FileMode.CreateNew && File.Exists(path))
            {
                throw new NinePException(17); // EEXIST
            }
        }

        var file = new FileStream(path, mode, access, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        if ((flags & Truncate) != 0 && file.CanWrite)
        {
            try { file.SetLength(0); }
            catch { file.Dispose(); throw; }
        }
        return file;
    }

    public static bool IsAppend(uint flags) => (flags & Append) != 0;
    public static bool OpensForWrite(uint flags) => (flags & (3 | Truncate)) != 0;

    public void SetAttributes(string relative, FileStream? openFile, uint mask, long size, DateTime? access, DateTime? modified)
    {
        string path = Resolve(relative);
        if ((mask & 8) != 0)
        {
            if (openFile is { CanWrite: true })
            {
                openFile.SetLength(size);
            }
            else
            {
                using var file = Open(relative, WriteOnly, create: false);
                file.SetLength(size);
            }
        }

        if (access is DateTime atime) File.SetLastAccessTimeUtc(path, atime);
        if (modified is DateTime mtime) File.SetLastWriteTimeUtc(path, mtime);
    }

    public void CreateDirectory(string relative)
    {
        string path = Resolve(relative, mayCreate: true);
        if (Directory.Exists(path) || File.Exists(path)) throw new NinePException(17);
        Directory.CreateDirectory(path);
    }

    public void Remove(string relative, bool directory)
    {
        if (relative.Length == 0) throw new NinePException(16); // EBUSY
        string path = Resolve(relative);
        if (directory) Directory.Delete(path);
        else File.Delete(path);
        _inodes.Remove(relative);
    }

    private string Resolve(string relative, bool mayCreate = false)
    {
        string current = _root;
        GetSafeAttributes(current);
        if (relative.Length == 0) return current;

        string[] segments = relative.Split(Path.DirectorySeparatorChar);
        for (int i = 0; i < segments.Length; i++)
        {
            current = Child(current, segments[i]);
            bool last = i == segments.Length - 1;
            FileAttributes attributes;
            try { attributes = GetSafeAttributes(current); }
            catch (FileNotFoundException) when (last && mayCreate) { break; }
            catch (DirectoryNotFoundException) when (last && mayCreate) { break; }
            if (!last && !attributes.HasFlag(FileAttributes.Directory)) throw new NinePException(20); // ENOTDIR
        }
        return current;
    }

    private static FileAttributes GetSafeAttributes(string path)
    {
        var attributes = File.GetAttributes(path);
        if (!IsShareable(path, attributes))
        {
            throw new UnauthorizedAccessException($"Only regular files and directories can be shared: {path}");
        }
        return attributes;
    }

    private static bool IsShareable(string path, FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return false;
        if (!OperatingSystem.IsLinux()) return true;

        // .NET attributes on Linux do not identify FIFOs or sockets.
        const int AtCurrentDirectory = -100, AtSymlinkNoFollow = 0x100;
        const uint StatxType = 1;
        return Statx(AtCurrentDirectory, path, AtSymlinkNoFollow, StatxType, out var stat) == 0 &&
            (stat.Mask & StatxType) != 0 && (stat.Mode & 0xf000) is 0x8000 or 0x4000; // S_IFREG, S_IFDIR
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out StatxResult result);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxResult
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
    }

    public readonly record struct Entry(bool Directory, ulong Inode, long Size, DateTime Access, DateTime Modified);
}

internal sealed class NinePException(uint errno) : IOException($"9P request failed with errno {errno}.")
{
    public uint Errno { get; } = errno;
}
