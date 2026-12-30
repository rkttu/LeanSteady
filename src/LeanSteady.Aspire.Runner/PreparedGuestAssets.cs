using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

internal static class PreparedGuestAssets
{
    public const string KernelRelease = "v0.3.0-261211-8c60aa6";
    public const string LocalDirectoryVariable = "LEANSTEADY_ASPIRE_ASSET_DIRECTORY";
    private const string Release = "v0.1.0-alpha.3-aspire-assets";
    private const string DownloadUrl = $"https://github.com/rkttu/LeanSteady/releases/download/{Release}/";
    private static readonly HttpClient Http = new();
    private static readonly Dictionary<string, Asset> Assets = LoadManifest();

    public static string KernelDirectory(string cache) => Path.Combine(cache, "kernel");

    public static string RootfsPath(string cache, string service) =>
        Path.Combine(cache, service, $"{service}-rootfs.tar");

    public static string PostgresTemplatePath(string cache) =>
        Path.Combine(cache, "postgres", "postgres-template.tar");

    public static Task PrepareAsync(string cache, string service, CancellationToken token)
    {
        string? local = Environment.GetEnvironmentVariable(LocalDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(local) && !Path.IsPathFullyQualified(local))
            throw new ArgumentException($"{LocalDirectoryVariable} must be an absolute path.");

        Task kernel = EnsureAsync(cache, Assets["kernel"], local, token);
        Task guests = service == "all"
            ? Task.WhenAll(EnsureAsync(cache, Assets["redis"], local, token),
                EnsureAsync(cache, Assets["postgres"], local, token))
            : EnsureAsync(cache, Assets[service], local, token);
        return Task.WhenAll(kernel, guests);
    }

    private static async Task EnsureAsync(string cache, Asset asset, string? local, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        using var assetLock = await GuestAssetCache.LockAsync(cache, asset.Id, token);
        string directory = Path.Combine(cache, asset.Id);
        GuestAssetCache.EnsureDirectory(directory);
        if (asset.Id == "kernel") GuestAssetCache.EnsureDirectory(Path.Combine(directory, "boot"));
        RemoveAbandonedStages(directory);

        var invalid = new List<AssetFile>();
        foreach (AssetFile file in asset.Files)
        {
            if (!await MatchesAsync(Path.Combine(directory, file.Path), file.Length, file.Sha256, token))
                invalid.Add(file);
        }
        if (invalid.Count == 0)
        {
            Console.WriteLine(FormattableString.Invariant(
                $"Prepared asset {asset.Id}: reused verified files in {elapsed.Elapsed.TotalSeconds:F3} s."));
            return;
        }

        string archiveDirectory = Path.Combine(cache, "archives");
        GuestAssetCache.EnsureDirectory(archiveDirectory);
        string archivePath = Path.Combine(archiveDirectory, asset.ArchiveName);
        await using var cached = await OpenVerifiedAsync(archivePath, asset.Length, asset.Sha256, token);
        var stage = Path.Combine(directory, $".install-{Guid.NewGuid():N}");
        GuestAssetCache.EnsureDirectory(stage);
        try
        {
            string stagedArchive = Path.Combine(stage, asset.ArchiveName);
            string source = "cached archive";
            var transfer = Stopwatch.StartNew();
            if (cached is null)
            {
                if (string.IsNullOrWhiteSpace(local))
                {
                    source = "GitHub download";
                    await DownloadAsync(asset, stagedArchive, token);
                }
                else
                {
                    source = "local archive";
                    await using var input = File.OpenRead(Path.Combine(local, asset.ArchiveName));
                    await CopyVerifiedAsync(input, stagedArchive, asset.Length, asset.Sha256, token);
                }
            }
            Console.WriteLine(FormattableString.Invariant(
                $"Prepared asset {asset.Id}: {source}, {asset.Length} bytes, transfer {transfer.Elapsed.TotalSeconds:F3} s."));

            var extract = Stopwatch.StartNew();
            using (var downloaded = cached is null ? File.OpenRead(stagedArchive) : null)
            {
                await ExtractAsync(asset, cached ?? downloaded!, stage, token);
            }
            token.ThrowIfCancellationRequested();
            if (cached is null) File.Move(stagedArchive, archivePath, overwrite: true);
            foreach (AssetFile file in invalid)
                File.Move(Path.Combine(stage, file.Path), Path.Combine(directory, file.Path), overwrite: true);
            Console.WriteLine(FormattableString.Invariant(
                $"Prepared asset {asset.Id}: installed verified files in {extract.Elapsed.TotalSeconds:F3} s."));
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    private static void RemoveAbandonedStages(string directory)
    {
        // The asset lease is held. Any stage left by this runner type belongs to an interrupted install.
        foreach (string path in Directory.EnumerateDirectories(directory, ".install-*"))
        {
            if (Guid.TryParseExact(Path.GetFileName(path).AsSpan(".install-".Length), "N", out _) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(path, recursive: true);
        }
    }

    private static async Task DownloadAsync(Asset asset, string destination, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            using var response = await Http.GetAsync(DownloadUrl + asset.ArchiveName,
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            await CopyVerifiedAsync(input, destination, asset.Length, asset.Sha256, timeout.Token);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out downloading {asset.ArchiveName}.", ex);
        }
    }

    private static async Task ExtractAsync(Asset asset, Stream inputArchive, string stage, CancellationToken token)
    {
        using var archive = new ZipArchive(inputArchive, ZipArchiveMode.Read, leaveOpen: true);
        var expected = asset.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            // Use the manifest paths for all writes. Reject extra entries, duplicates,
            // symlinks, non-regular files and paths outside the fixed layout.
            int type = (entry.ExternalAttributes >> 16) & 0xf000;
            if (!expected.Remove(entry.FullName, out AssetFile? file) ||
                entry.Length != file.Length ||
                type is not (0 or 0x8000) ||
                ((FileAttributes)entry.ExternalAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException($"{asset.ArchiveName} contains an unexpected ZIP entry.");

            string destination = Path.Combine(stage, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using Stream input = entry.Open();
            await CopyVerifiedAsync(input, destination, file.Length, file.Sha256, token);
        }
        if (expected.Count != 0)
            throw new InvalidDataException($"{asset.ArchiveName} is missing required files.");
    }

    private static async Task CopyVerifiedAsync(Stream input, string destination, long length, string sha256,
        CancellationToken token)
    {
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, bufferSize: 1, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int count;
            long total = 0;
            while ((count = await input.ReadAsync(buffer.AsMemory(), token)) != 0)
            {
                total += count;
                if (total > length)
                    throw new InvalidDataException($"Size mismatch for {Path.GetFileName(destination)}.");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }
            if (total != length || !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(sha256)))
                throw new InvalidDataException($"SHA-256 or size mismatch for {Path.GetFileName(destination)}.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<bool> MatchesAsync(string path, long length, string sha256, CancellationToken token)
    {
        await using var file = await OpenVerifiedAsync(path, length, sha256, token);
        return file is not null;
    }

    private static async Task<FileStream?> OpenVerifiedAsync(string path, long length, string sha256, CancellationToken token)
    {
        FileStream? file = null;
        try
        {
            GuestAssetCache.CheckEntry(path, directory: false);
            file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, bufferSize: 128 * 1024, useAsync: true);
            if (file.Length != length ||
                !(await SHA256.HashDataAsync(file, token)).AsSpan().SequenceEqual(Convert.FromHexString(sha256)))
                return null;
            file.Position = 0;
            FileStream verified = file;
            file = null;
            return verified;
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        finally
        {
            if (file is not null) await file.DisposeAsync();
        }
    }

    private static Dictionary<string, Asset> LoadManifest()
    {
        using var resource = typeof(PreparedGuestAssets).Assembly.GetManifestResourceStream("LeanSteady.Aspire.PreparedAssets.json")
            ?? throw new InvalidOperationException("The runner has no pinned prepared asset manifest.");
        var assets = JsonSerializer.Deserialize<Asset[]>(resource, JsonSerializerOptions.Web)
            ?.ToDictionary(asset => asset.Id, StringComparer.Ordinal);
        var layout = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["kernel"] = ["boot/initrd", "unkernel-asyncify.wasm"],
            ["redis"] = ["redis-rootfs.tar"],
            ["postgres"] = ["postgres-rootfs.tar", "postgres-template.tar"]
        };
        if (assets?.Count != layout.Count)
            throw new InvalidDataException("The pinned prepared asset manifest is incomplete.");
        foreach (var (id, paths) in layout)
        {
            if (!assets.TryGetValue(id, out Asset? asset) || !ValidPin(asset.Length, asset.Sha256) ||
                !asset.Files.Select(file => file.Path).Order(StringComparer.Ordinal).SequenceEqual(paths) ||
                asset.Files.Any(file => !ValidPin(file.Length, file.Sha256)))
                throw new InvalidDataException($"The pinned prepared asset manifest is invalid for {id}.");
        }
        return assets;
    }

    private static bool ValidPin(long length, string sha256) =>
        length > 0 && sha256.Length == 64 && sha256.All(Uri.IsHexDigit);

    private sealed record Asset(string Id, long Length, string Sha256, AssetFile[] Files)
    {
        public string ArchiveName => $"leansteady-aspire-alpha.3-{Id}.zip";
    }

    private sealed record AssetFile(string Path, long Length, string Sha256);
}
