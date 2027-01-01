using System.Formats.Tar;
using System.IO.Compression;

namespace LeanSteady.Sdk;

internal sealed record RootfsArchive(string? ExpandedPath, int FilesystemMiB, int WritableMiB, int MemoryMiB) : IDisposable
{
    private const int MiB = 1024 * 1024;
    private const int MaxMemoryMiB = 2048;
    private const int RuntimeReserveMiB = 192;
    private const int MinWritableMiB = 64;
    private const int MinExplicitWritableMiB = 16;
    private const int PreferredWritableMiB = 768;
    private const int MemoryAlignmentMiB = 64;
    private const string TarTool = "busybox.unkernel-import";
    private const string ImageTooLarge = "The expanded rootfs archive exceeds the guest memory limit. Use an EROFS or ext4 image for this rootfs.";

    public static void ValidateMemorySize(int memoryMiB)
    {
        if (memoryMiB is < 256 or > MaxMemoryMiB || memoryMiB % MemoryAlignmentMiB != 0)
            throw new ArgumentOutOfRangeException(nameof(memoryMiB), "Use 256 to 2048 MiB in multiples of 64.");
    }

    public static async Task<RootfsArchive> PrepareAsync(string path, bool gzip, CancellationToken cancellationToken,
        int? explicitMemoryMiB = null)
    {
        string? expanded = gzip ? Path.GetTempFileName() : null;
        try
        {
            if (expanded is not null) await DecompressAsync(path, expanded, cancellationToken).ConfigureAwait(false);
            using var input = File.OpenRead(expanded ?? path);
            return await InspectAsync(input, path, expanded, cancellationToken, explicitMemoryMiB).ConfigureAwait(false);
        }
        catch
        {
            if (expanded is not null) File.Delete(expanded);
            throw;
        }
    }

    private static async Task DecompressAsync(string path, string expanded, CancellationToken cancellationToken)
    {
        using var source = File.OpenRead(path);
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var destination = File.Create(expanded);
        byte[] buffer = new byte[128 * 1024];
        int count;
        while ((count = await gzip.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (destination.Position + count > MaxMemoryMiB * (long)MiB)
                throw new InvalidDataException(ImageTooLarge);
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<RootfsArchive> InspectAsync(Stream input, string path, string? expanded,
        CancellationToken cancellationToken, int? explicitMemoryMiB)
    {
        using var reader = new TarReader(input, leaveOpen: true);
        int minimumWritableMiB = explicitMemoryMiB.HasValue ? MinExplicitWritableMiB : MinWritableMiB;
        long bytes = 0;
        TarEntry? entry;
        while ((entry = await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false)) is not null)
        {
            if (entry.EntryType == TarEntryType.GlobalExtendedAttributes) continue;
            ValidatePath(entry.Name);
            if (entry.EntryType == TarEntryType.HardLink) ValidatePath(entry.LinkName);

            // Allow for page rounding, inode metadata and directories in the guest's tmpfs.
            const int Page = 4096;
            if (entry.Length > MaxMemoryMiB * (long)MiB)
                throw new InvalidDataException(ImageTooLarge);
            bytes += ((entry.Length + Page - 1) / Page + 1) * Page;
            if (bytes > (MaxMemoryMiB - RuntimeReserveMiB - minimumWritableMiB) * (long)MiB)
                throw new InvalidDataException(ImageTooLarge);
        }
        if (bytes == 0) throw new InvalidDataException($"Rootfs archive '{path}' is empty.");

        // The extracted root and overlay both live in RAM. Budget their limits separately.
        int filesystemMiB = (int)((bytes + MiB - 1) / MiB) + 16;
        int availableMiB = (explicitMemoryMiB ?? MaxMemoryMiB) - filesystemMiB - RuntimeReserveMiB;
        if (explicitMemoryMiB is int fixedMiB)
        {
            if (availableMiB < minimumWritableMiB)
                throw new InvalidDataException($"The rootfs archive requires {filesystemMiB} MiB. " +
                    $"The {fixedMiB} MiB guest budget must leave {RuntimeReserveMiB} MiB for the runtime and " +
                    $"at least {minimumWritableMiB} MiB for the writable overlay.");
            return new RootfsArchive(expanded, filesystemMiB, Math.Min(PreferredWritableMiB, availableMiB), fixedMiB);
        }
        if (availableMiB < minimumWritableMiB)
            throw new InvalidDataException(ImageTooLarge);
        int writableMiB = Math.Min(PreferredWritableMiB, availableMiB);
        int requestedMiB = filesystemMiB + writableMiB + RuntimeReserveMiB;
        int memoryMiB = (requestedMiB + MemoryAlignmentMiB - 1) / MemoryAlignmentMiB * MemoryAlignmentMiB;
        return new RootfsArchive(expanded, filesystemMiB, writableMiB, memoryMiB);
    }

    private static void ValidatePath(string path)
    {
        if (path.Length == 0 || path[0] == '/' || Array.Exists(path.Split('/'), part => part == ".." || part == TarTool))
            throw new InvalidDataException($"Invalid path '{path}' in the rootfs archive.");
    }

    public string CreateBootScript(bool interactive, bool isOci) => FormattableString.Invariant($$"""
        set -e
        if [ "${1-}" = guest ]; then
            base=/run/kw-lower/bin
            if [ {{(isOci ? 1 : 0)}} = 1 ]; then
                export PATH="$base"
                mkdir -p /dev/shm
                mount -t tmpfs -o nosuid,nodev,mode=1777 tmpfs /dev/shm
                ln -s /proc/self/fd /dev/fd
                ln -s /proc/self/fd/0 /dev/stdin
                ln -s /proc/self/fd/1 /dev/stdout
                ln -s /proc/self/fd/2 /dev/stderr
                ip link set lo up
                exec /run/kw-lower/kw/layer/usr/bin/kwbox tty serve
            fi
            export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin TERM=xterm
            /usr/lib/kw/rc
            /usr/lib/kw/net background
            serve() {
                /usr/lib/kw/net wait || :
                exec /usr/bin/kwbox tty serve
            }
            if [ {{(interactive ? 1 : 0)}} = 1 ]; then
                serve </dev/null &
                "$base/setsid" -c /usr/bin/kwbox tty login </dev/hvc0 >/dev/hvc0 2>&1 || :
                exec "$base/poweroff" -f
            fi
            serve
        fi

        export PATH=/bin
        trap 'echo "Rootfs archive boot failed." >&2' EXIT
        mount -t devtmpfs devtmpfs /dev
        mount -t proc proc /proc
        mount -t sysfs sysfs /sys
        mount -t tmpfs -o nosuid,nodev,mode=755 tmpfs /run
        mount -t tmpfs -o mode=755,size={{FilesystemMiB}}m tmpfs /kw/distro

        echo 'Importing rootfs archive inside Linux.'
        cp /bin/busybox /kw/distro/{{TarTool}}
        chroot /kw/distro /{{TarTool}} tar -xf - --numeric-owner </dev/wda
        rm /kw/distro/{{TarTool}}
        mount -o remount,ro /kw/distro

        mount -t tmpfs -o mode=755,size={{WritableMiB}}m tmpfs /kw/tmp
        mkdir /kw/tmp/upper /kw/tmp/work
        mount -t overlay overlay -o lowerdir={{(isOci ? "/kw/distro" : "/kw/layer:/kw/distro")}},upperdir=/kw/tmp/upper,workdir=/kw/tmp/work,redirect_dir=off,index=off,xino=off,metacopy=off /mnt
        if [ {{(isOci ? 0 : 1)}} = 1 ] && ! chroot /mnt /bin/sh -ec '{{RootfsImage.CheckCommand}}'; then
            echo 'The archive must contain a {{RootfsImage.SupportedDistributions}} ARM64 root filesystem with a working /bin/sh.' >&2
            exit 1
        fi
        mkdir -p /mnt/dev /mnt/proc /mnt/sys /mnt/run /mnt/tmp
        mount -o remount,ro /
        for fs in dev proc sys run; do mount --move "/$fs" "/mnt/$fs"; done
        mount -t tmpfs -o mode=1777,nosuid,nodev tmpfs /mnt/tmp
        mkdir -p /mnt/run/kw-lower
        cd /mnt
        pivot_root . run/kw-lower
        cd /
        trap - EXIT
        exec /run/kw-lower/bin/busybox sh /run/kw-lower/{{MountBoot.InitScript}} guest
        """);

    public void Dispose()
    {
        if (ExpandedPath is not null) File.Delete(ExpandedPath);
    }
}
