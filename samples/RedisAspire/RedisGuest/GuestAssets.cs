using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using LeanSteady.Sdk;

internal static class GuestAssets
{
    public const string KernelRelease = "v0.3.0-261211-8c60aa6";
    private const string KernelSha256 = "00c447f7a6ff672b773d002b7e917982f436cf188a5a858f680d78798e084b69";
    private const string Alpine = "https://dl-cdn.alpinelinux.org/alpine/v3.25/";
    private static readonly Asset Rootfs = new(
        "releases/aarch64/alpine-minirootfs-3.25.0-aarch64.tar.gz",
        "d5b86450b26f7c28fd3a9384615e5b7054d1fb16addcabd8444478598dfb7672");
    private static readonly Asset Redis = new(
        "community/aarch64/redis-8.8.1-r0.apk",
        "5d3b10311fc730fbc3fb60777c772cd8ff761d40baea7d743512af0f09b95254");
    private const string RedisPath = "usr/bin/redis-server";
    private const string PreparedRootfs = "redis-rootfs.tar";
    private const string RootfsReceipt = "rootfs.json";
    private const string KernelReceipt = "kernel.json";
    private static string RootfsRecipe => $"alpine-redis-server-tar-v1:{Rootfs.Sha256}:{Redis.Sha256}";
    private static string KernelRecipe => $"leansteady-asyncify-binaryen-132-v1:{KernelRelease}:{KernelSha256}";
    private static readonly string[] KernelFiles = ["unkernel-up.wasm", "unkernel-asyncify.wasm", "boot/initrd"];

    public static string KernelDirectory(string directory) => Path.Combine(directory, KernelRelease);

    public static async Task<string> PrepareAsync(string directory, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        string kernelDirectory = KernelDirectory(directory);
        bool kernelReady = await VerifyKernelAsync(kernelDirectory, cancellationToken);
        bool rootfsReady = await VerifyReceiptAsync(directory, RootfsReceipt, RootfsRecipe, [PreparedRootfs],
            cancellationToken);
        if (!kernelReady)
        {
            await LeanSteadyBundle.BuildFromReleaseAsync(kernelDirectory, KernelRelease, KernelSha256,
                Console.WriteLine, cancellationToken);
            await WriteReceiptAsync(kernelDirectory, KernelReceipt, KernelRecipe, KernelFiles, cancellationToken);
        }
        Console.WriteLine($"Kernel preparation: {(kernelReady ? "reused" : "built")}, elapsed {elapsed.Elapsed.TotalSeconds:F3} s.");
        elapsed.Restart();
        if (!rootfsReady)
        {
            using var http = new HttpClient();
            await Task.WhenAll(DownloadAsync(http, directory, Rootfs, cancellationToken),
                DownloadAsync(http, directory, Redis, cancellationToken));
            await PrepareRootfsAsync(directory, cancellationToken);
            await WriteReceiptAsync(directory, RootfsReceipt, RootfsRecipe, [PreparedRootfs], cancellationToken);
        }
        Console.WriteLine($"Redis rootfs preparation: {(rootfsReady ? "reused" : "built")}, elapsed {elapsed.Elapsed.TotalSeconds:F3} s.");
        return Path.Combine(directory, PreparedRootfs);
    }

    public static async Task<string> VerifyAsync(string directory, CancellationToken cancellationToken)
    {
        if (!await VerifyKernelAsync(KernelDirectory(directory), cancellationToken) ||
            !await VerifyReceiptAsync(directory, RootfsReceipt, RootfsRecipe, [PreparedRootfs], cancellationToken))
            throw new InvalidDataException($"Missing or changed guest artifacts in '{directory}'. Run the sample Prepare.ps1 script.");

        return Path.Combine(directory, PreparedRootfs);
    }

    private static async Task PrepareRootfsAsync(string directory, CancellationToken cancellationToken)
    {
        const string install = """
            set -eu
            test "$(uname -m)" = aarch64
            test "$(cat /proc/sys/kernel/randomize_va_space)" = 2
            /sbin/apk --no-network --repositories-file /dev/null add "$1"
            test -x /usr/bin/redis-server
            /usr/bin/redis-server --version
            """;
        string alpine = Path.Combine(directory, Rootfs.FileName);
        string package = Path.Combine(directory, Redis.FileName);
        using var executable = new MemoryStream();
        await using (var kernel = await LeanSteadyKernel.CompileAsync(KernelDirectory(directory), Console.WriteLine,
            cancellationToken))
        await using (var linux = await kernel.BootRootfsAsync(alpine, startupTimeout: TimeSpan.FromMinutes(2),
            cancellationToken: cancellationToken))
        {
            const string guestPackage = "/tmp/redis.apk";
            await using var apk = File.OpenRead(package);
            await linux.WriteFileAsync(guestPackage, apk, cancellationToken);
            int exit = await linux.RunAsync("/bin/sh", ["-c", install, "redis-install", guestPackage],
                standardOutput: Console.OpenStandardOutput(), standardError: Console.OpenStandardError(),
                cancellationToken: cancellationToken);
            if (exit != 0) throw new InvalidDataException($"Redis package installation failed (exit {exit}).");
            await linux.ReadFileAsync("/" + RedisPath, executable, cancellationToken);
        }

        executable.Position = 0;
        string destination = Path.Combine(directory, PreparedRootfs);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var input = File.OpenRead(alpine))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var reader = new TarReader(gzip))
            using (var output = File.Create(temporary))
            using (var writer = new TarWriter(output))
            {
                TarEntry? entry;
                while ((entry = await reader.GetNextEntryAsync(copyData: false, cancellationToken)) is not null)
                {
                    string name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
                    if (name.TrimEnd('/') == RedisPath)
                        throw new InvalidDataException("The Alpine rootfs already contains redis-server.");
                    await writer.WriteEntryAsync(entry, cancellationToken);
                }
                await writer.WriteEntryAsync(new UstarTarEntry(TarEntryType.RegularFile, RedisPath)
                {
                    DataStream = executable,
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                    ModificationTime = DateTimeOffset.UnixEpoch
                }, cancellationToken);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static Task<bool> VerifyKernelAsync(string directory, CancellationToken cancellationToken) =>
        VerifyReceiptAsync(directory, KernelReceipt, KernelRecipe, KernelFiles, cancellationToken);

    private static async Task<bool> VerifyReceiptAsync(string directory, string name, string recipe, string[] files,
        CancellationToken cancellationToken)
    {
        var receipt = await ArtifactFiles.ReadJsonAsync<Receipt>(Path.Combine(directory, name), cancellationToken);
        if (receipt?.Recipe != recipe || receipt.Files is null || receipt.Files.Count != files.Length) return false;
        foreach (string file in files)
        {
            if (!receipt.Files.TryGetValue(file, out string? hash) ||
                (file == KernelFiles[0] && hash != KernelSha256) ||
                !await MatchesAsync(Path.Combine(directory, file), hash, cancellationToken))
                return false;
        }
        return true;
    }

    private static async Task WriteReceiptAsync(string directory, string name, string recipe, string[] files,
        CancellationToken cancellationToken)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in files)
            hashes.Add(path, await ArtifactFiles.HashAsync(Path.Combine(directory, path), cancellationToken));
        await ArtifactFiles.WriteJsonAsync(Path.Combine(directory, name), new Receipt(recipe, hashes), cancellationToken);
    }

    private static async Task DownloadAsync(HttpClient http, string directory, Asset asset, CancellationToken cancellationToken)
    {
        string destination = Path.Combine(directory, asset.FileName);
        if (await MatchesAsync(destination, asset.Sha256, cancellationToken))
        {
            Console.WriteLine($"Verified cached {asset.FileName}.");
            return;
        }

        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await http.GetAsync(Alpine + asset.Path, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using (var output = File.Create(temporary))
            {
                await response.Content.CopyToAsync(output, cancellationToken);
            }
            if (!await MatchesAsync(temporary, asset.Sha256, cancellationToken))
                throw new InvalidDataException($"SHA-256 mismatch for {asset.FileName}.");

            File.Move(temporary, destination, overwrite: true);
            Console.WriteLine($"Downloaded and verified {asset.FileName}.");
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static async Task<bool> MatchesAsync(string path, string expected, CancellationToken cancellationToken)
        => File.Exists(path) && await ArtifactFiles.HashAsync(path, cancellationToken) == expected;

    private sealed record Receipt(string Recipe, Dictionary<string, string> Files);
    private sealed record Asset(string Path, string Sha256)
    {
        public string FileName => System.IO.Path.GetFileName(Path);
    }
}
