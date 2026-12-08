namespace LeanSteady.Sdk;

internal sealed record DebianRootfs(string ImagePath, DebianArchive? Archive = null) : IDisposable
{
    public const string BootArguments = "console=hvc0 rdinit=/init";
    public const string CheckCommand = ". /etc/os-release && test \"$ID\" = debian";
    private const string FileName = "debian.erofs";
    private const string Sha256 = "3287d779063081d036e1e616ef0b41c601736ad46ad778ad048644a26eaa7450";

    public static async Task<DebianRootfs> ResolveAsync(string artifactDirectory, string? imagePath, Action<string> report,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (imagePath is not null)
        {
            string fullPath = Path.GetFullPath(imagePath);
            bool gzip = fullPath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                fullPath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
                fullPath.EndsWith(".wsl", StringComparison.OrdinalIgnoreCase);
            if (!gzip && !fullPath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) return new DebianRootfs(fullPath);

            report($"Inspecting Debian rootfs archive '{fullPath}'.");
            var archive = await DebianArchive.PrepareAsync(fullPath, gzip, cancellationToken).ConfigureAwait(false);
            return new DebianRootfs(fullPath, archive);
        }

        string directory = Path.Combine(artifactDirectory, "distros", LeanSteadyBundle.Release);
        string path = Path.Combine(directory, FileName);
        if (await IsVerifiedAsync(path, cancellationToken).ConfigureAwait(false)) return new DebianRootfs(path);

        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.download");
        try
        {
            report($"Downloading Debian rootfs for unkernel {LeanSteadyBundle.Release}.");
            await LeanSteadyBundle.DownloadAsync(LeanSteadyBundle.ReleaseAsset(FileName), temporary, Sha256, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporary, path, overwrite: true);
            }
            catch (IOException)
            {
                if (!await IsVerifiedAsync(path, cancellationToken).ConfigureAwait(false)) throw;
            }
            return new DebianRootfs(path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static async Task<bool> IsVerifiedAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            string hash = await LeanSteadyBundle.HashAsync(path, sha512: false, cancellationToken).ConfigureAwait(false);
            return string.Equals(hash, Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    public void Dispose() => Archive?.Dispose();
}
