using System.IO.Compression;
using System.Security.Cryptography;
using LeanSteady.Sdk;

namespace LeanSteady.Cli;

internal static class OciPreparedKernel
{
    private const string Release = "v0.3.0-261211-8c60aa6";
    private const string ArchiveName = "leansteady-aspire-alpha.3-kernel.zip";
    private const string ArchiveUrl =
        "https://github.com/rkttu/LeanSteady/releases/download/v0.1.0-alpha.3-aspire-assets/" + ArchiveName;
    private const string LocalAssetsVariable = "LEANSTEADY_KERNEL_ASSET_DIRECTORY";
    private static readonly Asset Archive = new(ArchiveName, 15361157,
        "4d05a92c334062ccc6542d6d29691a081c99be04eef9841a0103f43abcddb089");
    private static readonly Asset[] BootFiles =
    [
        new("boot/initrd", 1612900, "c732461fb5089c3f432468c626c7754df8d2af0190acceb984f3568de2358a95"),
        new("unkernel-asyncify.wasm", 32450772, "6477486e15a478985d7602faafd7154f84c8145a8dd61731aeb33da3ce302999")
    ];

    public static async Task<string> GetAsync(string cache, Action<string> report, CancellationToken token)
    {
        string directory = Path.Combine(cache, "kernel", Release);
        var missing = new List<Asset>();
        foreach (var file in BootFiles)
        {
            if (!await IsVerifiedAsync(directory, file, token)) missing.Add(file);
        }
        if (missing.Count == 0) return directory;

        Directory.CreateDirectory(Path.Combine(directory, "boot"));
        string staging = Path.Combine(directory, $".install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            using var cached = await OpenVerifiedAsync(directory, Archive, token);
            if (cached is null)
            {
                string? local = Environment.GetEnvironmentVariable(LocalAssetsVariable);
                if (!string.IsNullOrEmpty(local))
                {
                    if (!Path.IsPathFullyQualified(local))
                        throw new ArgumentException($"{LocalAssetsVariable} requires an absolute path.");
                    using var source = await OpenVerifiedAsync(local, Archive, token)
                        ?? throw new InvalidDataException($"The local {ArchiveName} is missing or failed verification.");
                    using var destination = File.Create(Path.Combine(staging, ArchiveName));
                    await source.CopyToAsync(destination, token);
                }
                else
                {
                    report($"Downloading the prepared official unkernel {Release} bundle.");
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    try
                    {
                        await LeanSteadyBundle.DownloadAsync(ArchiveUrl, Path.Combine(staging, ArchiveName),
                            Archive.Sha256, timeout.Token);
                    }
                    catch (OperationCanceledException error) when (!token.IsCancellationRequested)
                    {
                        throw new TimeoutException($"Timed out downloading {ArchiveName}.", error);
                    }
                }
            }

            using (var verified = cached is null
                ? await OpenVerifiedAsync(staging, Archive, token)
                    ?? throw new InvalidDataException($"The downloaded {ArchiveName} failed verification.")
                : null)
            using (var zip = new ZipArchive(cached ?? verified!, ZipArchiveMode.Read, leaveOpen: true))
            {
                if (zip.Entries.Count != BootFiles.Length)
                    throw new InvalidDataException("The prepared kernel bundle contains unexpected entries.");
                foreach (var file in missing)
                {
                    var entry = zip.GetEntry(file.Name);
                    if (entry is null || entry.Length != file.Size)
                        throw new InvalidDataException($"The prepared kernel bundle has an invalid {file.Name} entry.");
                    string path = Path.Combine(staging, file.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using (var output = File.Create(path))
                    using (var input = entry.Open())
                        await input.CopyToAsync(output, token);
                    if (!await IsVerifiedAsync(staging, file, token))
                        throw new InvalidDataException($"The extracted {file.Name} failed verification.");
                }
            }

            if (cached is null) await PublishAsync(staging, directory, Archive, token);
            foreach (var file in missing) await PublishAsync(staging, directory, file, token);
            return directory;
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private static async Task PublishAsync(string staging, string directory, Asset asset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (!await IsVerifiedAsync(directory, asset, token))
                File.Move(Path.Combine(staging, asset.Name), Path.Combine(directory, asset.Name), overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A concurrent installer may have published the identical file and a guest may have opened it.
            if (!await IsVerifiedAsync(directory, asset, token)) throw;
        }
    }

    private static async Task<bool> IsVerifiedAsync(string directory, Asset asset, CancellationToken token)
    {
        using var file = await OpenVerifiedAsync(directory, asset, token);
        return file is not null;
    }

    private static async Task<FileStream?> OpenVerifiedAsync(string directory, Asset asset, CancellationToken token)
    {
        FileStream? file = null;
        try
        {
            string path = Path.Combine(directory, asset.Name);
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException($"Unexpected file type for prepared kernel asset {asset.Name}.");
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (file.Length != asset.Size ||
                Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) != asset.Sha256)
                return null;
            file.Position = 0;
            var verified = file;
            file = null;
            return verified;
        }
        catch (IOException error) when (error is DirectoryNotFoundException or FileNotFoundException)
        {
            return null;
        }
        finally
        {
            if (file is not null) await file.DisposeAsync();
        }
    }

    private sealed record Asset(string Name, long Size, string Sha256);
}
