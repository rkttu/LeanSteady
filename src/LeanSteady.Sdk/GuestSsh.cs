using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace LeanSteady.Sdk;

internal static class GuestSsh
{
    public const int Port = 22;
    private const string Alpine = "https://dl-cdn.alpinelinux.org/alpine/v3.24/main/aarch64/";
    private const string DirectoryName = "run/unkernel-ssh";
    private const string HostAlgorithm = "ecdsa-sha2-nistp256";
    private static readonly Package[] Packages =
    [
        new("openssh-server-10.3_p1-r2.apk", "51d8d9821c862a71502d67e650b3c94da0e2a4c5e6175a227bc0db8a189dfbfd",
            ["usr/sbin/sshd", "usr/lib/ssh/sshd-auth", "usr/lib/ssh/sshd-session"]),
        new("musl-1.2.6-r3.apk", "2e17864102278d9049c3a56f1bceed9e8cf287065617e579325123443daed8a5",
            ["lib/ld-musl-aarch64.so.1", "lib/libc.musl-aarch64.so.1"]),
        new("libcrypto3-3.5.10-r0.apk", "98038bb712e8e3e9c89e892760c509c4ae2f48a8052d5a5d10973b69c0379ee2",
            ["usr/lib/libcrypto.so.3"]),
        new("zlib-1.4-r0.apk", "d3e30d012a3445222b0b4a28f1d4d97ce67387f8b48561921111696da174f0de",
            ["usr/lib/libz.so.1", "usr/lib/libz.so.1.4"])
    ];

    private const string Config = """
        Port 22
        ListenAddress 127.0.0.1
        HostKey /run/unkernel-ssh/host_key
        PidFile /run/unkernel-ssh/sshd.pid
        AuthorizedKeysFile /run/unkernel-ssh/authorized_keys
        PermitRootLogin prohibit-password
        AllowUsers root
        StrictModes yes
        PubkeyAuthentication yes
        PasswordAuthentication no
        KbdInteractiveAuthentication no
        AuthenticationMethods publickey
        UseDNS no
        Subsystem sftp internal-sftp
        """;

    public const string StartScript = """
        set -e
        umask 022
        mkdir -p /run/unkernel-ssh /var/empty /lib /usr/lib/ssh /usr/sbin
        chmod 700 /run/unkernel-ssh
        stat -c %a / > /run/unkernel-ssh/root.mode
        chmod go-w /
        chmod 755 /var/empty
        /bin/busybox tar -xf - -C /
        if ! grep -q '^sshd:' /etc/group; then
            printf 'sshd:x:74:\n' >> /etc/group
        fi
        if ! grep -q '^sshd:' /etc/passwd; then
            printf 'sshd:x:74:74:sshd:/var/empty:/bin/false\n' >> /etc/passwd
        fi
        /usr/sbin/sshd -t -f /run/unkernel-ssh/sshd_config
        /usr/sbin/sshd -E /run/unkernel-ssh/sshd.log -f /run/unkernel-ssh/sshd_config
        i=0
        until [ -s /run/unkernel-ssh/sshd.pid ] && grep -q ' 0100007F:0016 00000000:0000 0A ' /proc/net/tcp; do
            i=$((i + 1))
            [ "$i" -lt 100 ] || { echo 'Guest sshd did not start listening.' >&2; exit 1; }
            sleep 0.05
        done
        """;

    public const string StopScript = """
        set -e
        if [ -r /run/unkernel-ssh/sshd.pid ]; then
            kill "$(cat /run/unkernel-ssh/sshd.pid)" 2>/dev/null || :
            i=0
            while grep -q ' 0100007F:0016 00000000:0000 0A ' /proc/net/tcp; do
                i=$((i + 1))
                [ "$i" -lt 40 ] || exit 1
                sleep 0.05
            done
        fi
        if [ -s /run/unkernel-ssh/root.mode ]; then
            chmod "$(cat /run/unkernel-ssh/root.mode)" /
        fi
        rm -f /run/unkernel-ssh/root.mode /run/unkernel-ssh/sshd.pid /run/unkernel-ssh/host_key /run/unkernel-ssh/authorized_keys
        """;

    public static string ValidateKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        string line = key.Trim();
        if (line.Length > 16384 || line.Any(character => char.IsControl(character) && character != '\t'))
        {
            throw InvalidKey();
        }

        string[] fields = line.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 2 || !IsKeyType(fields[0])) throw InvalidKey();
        byte[] data;
        try { data = Convert.FromBase64String(fields[1]); }
        catch (FormatException) { throw InvalidKey(); }
        byte[] algorithm = Encoding.ASCII.GetBytes(fields[0]);
        if (data.Length <= 4 + algorithm.Length || BinaryPrimitives.ReadInt32BigEndian(data) != algorithm.Length ||
            !data.AsSpan(4, algorithm.Length).SequenceEqual(algorithm))
        {
            throw InvalidKey();
        }
        return fields[0] + " " + fields[1];

        static bool IsKeyType(string type) => type is "ssh-ed25519" or "ssh-rsa" or
            "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521" or
            "sk-ssh-ed25519@openssh.com" or "sk-ecdsa-sha2-nistp256@openssh.com";
        static ArgumentException InvalidKey() => new("Provide one OpenSSH public key line.", nameof(key));
    }

    public static async Task<(MemoryStream Archive, string HostKey)> CreateAsync(string artifactDirectory, string key,
        CancellationToken cancellationToken)
    {
        string cache = Path.Combine(artifactDirectory, "ssh-packages");
        Directory.CreateDirectory(cache);
        byte[][] packages = await Task.WhenAll(Packages.Select(package => LoadAsync(cache, package, cancellationToken)))
            .ConfigureAwait(false);
        using var hostKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var archive = new MemoryStream();
        try
        {
            using (var writer = new TarWriter(archive, TarEntryFormat.Ustar, leaveOpen: true))
            {
                for (int i = 0; i < Packages.Length; i++)
                {
                    WritePackage(writer, Packages[i], packages[i], cancellationToken);
                }
                WritePrivateFile(writer, "host_key", hostKey.ExportECPrivateKeyPem() + "\n");
                WritePrivateFile(writer, "authorized_keys", key + "\n");
                WritePrivateFile(writer, "sshd_config", Config + "\n");
            }
            archive.Position = 0;
            return (archive, FormatHostKey(hostKey.ExportParameters(false)));
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> LoadAsync(string cache, Package package, CancellationToken cancellationToken)
    {
        string target = Path.Combine(cache, package.Name);
        if (File.Exists(target))
        {
            byte[] cached = await File.ReadAllBytesAsync(target, cancellationToken).ConfigureAwait(false);
            if (Convert.ToHexStringLower(SHA256.HashData(cached)) == package.Sha256) return cached;
        }

        string temporary = target + "." + Guid.NewGuid().ToString("N");
        try
        {
            await LeanSteadyBundle.DownloadAsync(Alpine + package.Name, temporary, package.Sha256, cancellationToken)
                .ConfigureAwait(false);
            byte[] downloaded = await File.ReadAllBytesAsync(temporary, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, target, overwrite: true);
            return downloaded;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void WritePackage(TarWriter writer, Package package, byte[] data, CancellationToken cancellationToken)
    {
        using var file = new MemoryStream(data, writable: false);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        var expected = new HashSet<string>(package.Files, StringComparer.Ordinal);
        while (reader.GetNextEntry() is { } entry)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!expected.Remove(entry.Name)) continue;
            writer.WriteEntry(entry);
            if (expected.Count == 0) return;
        }
        throw new InvalidDataException($"{package.Name} does not contain {string.Join(", ", expected)}.");
    }

    private static void WritePrivateFile(TarWriter writer, string name, string text)
    {
        using var data = new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
        writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, $"{DirectoryName}/{name}")
        {
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            DataStream = data
        });
    }

    private static string FormatHostKey(ECParameters key)
    {
        byte[] point = [4, .. key.Q.X!, .. key.Q.Y!];
        using var blob = new MemoryStream();
        WriteField(Encoding.ASCII.GetBytes(HostAlgorithm));
        WriteField("nistp256"u8);
        WriteField(point);
        return $"{HostAlgorithm} {Convert.ToBase64String(blob.ToArray())}";

        void WriteField(ReadOnlySpan<byte> field)
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(length, field.Length);
            blob.Write(length);
            blob.Write(field);
        }
    }

    private sealed record Package(string Name, string Sha256, string[] Files);
}
