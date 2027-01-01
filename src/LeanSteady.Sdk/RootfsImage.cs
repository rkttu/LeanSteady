namespace LeanSteady.Sdk;

internal sealed record RootfsImage(string ImagePath, RootfsArchive? Archive = null, bool IsOci = false) : IDisposable
{
    public const string BootArguments = "console=hvc0 rdinit=/init";
    public const string SupportedDistributions = "Debian, Alpine, Fedora, Ubuntu, openSUSE, Azure Linux 4.0, Arch Linux ARM, Kali, Gentoo, " +
        "Oracle Linux, CentOS Stream, AlmaLinux, or Rocky Linux";
    public const string CheckCommand = ". /etc/os-release && case \"$ID\" in " +
        "debian|alpine|fedora|ubuntu|opensuse|opensuse-leap|opensuse-tumbleweed|arch|archarm|kali|gentoo|" +
        "ol|centos|almalinux|rocky) : ;; " +
        "azurelinux) [ \"$VERSION_ID\" = 4.0 ] ;; *) false ;; esac";
    private const string DebianImageName = "debian.erofs";
    private const string DebianImageSha256 = "3287d779063081d036e1e616ef0b41c601736ad46ad778ad048644a26eaa7450";

    public static async Task<RootfsImage> ResolveAsync(string artifactDirectory, string? imagePath, Action<string> report,
        CancellationToken cancellationToken, int? archiveMemoryMiB = null, bool isOci = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (imagePath is not null)
        {
            string fullPath = Path.GetFullPath(imagePath);
            bool gzip = fullPath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                fullPath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
                fullPath.EndsWith(".wsl", StringComparison.OrdinalIgnoreCase);
            if (!gzip && !fullPath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            {
                if (archiveMemoryMiB is not null) throw new ArgumentException("A rootfs archive is required.", nameof(imagePath));
                return new RootfsImage(fullPath);
            }

            report($"Inspecting rootfs archive '{fullPath}'.");
            var archive = await RootfsArchive.PrepareAsync(fullPath, gzip, cancellationToken, archiveMemoryMiB).ConfigureAwait(false);
            if (archiveMemoryMiB is not null)
                report($"Rootfs archive budget: {archive.MemoryMiB} MiB RAM, {archive.FilesystemMiB} MiB archive, {archive.WritableMiB} MiB writable overlay.");
            return new RootfsImage(fullPath, archive, isOci);
        }

        string directory = Path.Combine(artifactDirectory, "distros", LeanSteadyBundle.Release);
        string path = Path.Combine(directory, DebianImageName);
        if (await IsDebianImageVerifiedAsync(path, cancellationToken).ConfigureAwait(false)) return new RootfsImage(path);

        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.download");
        try
        {
            report($"Downloading Debian rootfs for unkernel {LeanSteadyBundle.Release}.");
            await LeanSteadyBundle.DownloadAsync(LeanSteadyBundle.ReleaseAsset(DebianImageName), temporary,
                DebianImageSha256, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporary, path, overwrite: true);
            }
            catch (IOException)
            {
                if (!await IsDebianImageVerifiedAsync(path, cancellationToken).ConfigureAwait(false)) throw;
            }
            return new RootfsImage(path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static async Task<bool> IsDebianImageVerifiedAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            string hash = await LeanSteadyBundle.HashAsync(path, sha512: false, cancellationToken).ConfigureAwait(false);
            return string.Equals(hash, DebianImageSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    public void Dispose() => Archive?.Dispose();
}
