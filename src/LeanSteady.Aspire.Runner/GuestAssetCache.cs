internal static class GuestAssetCache
{
    public static string DirectoryPath()
    {
        string? configured = Environment.GetEnvironmentVariable("LEANSTEADY_ASPIRE_CACHE");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);

        string? cacheRoot = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : UnixCacheRoot();
        if (string.IsNullOrEmpty(cacheRoot))
            throw new InvalidOperationException("Set LEANSTEADY_ASPIRE_CACHE to a writable per-user directory.");
        return Path.Combine(cacheRoot, "LeanSteady", "Aspire", "v2");
    }

    private static string? UnixCacheRoot()
    {
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is string xdgCache &&
            Path.IsPathFullyQualified(xdgCache))
            return xdgCache;

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(home)) return null;
        return OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Caches") : Path.Combine(home, ".cache");
    }

    public static void EnsureDirectory(string path)
    {
        CheckEntry(path, directory: true);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        CheckEntry(path, directory: true);
    }

    public static void CheckEntry(string path, bool directory)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }
        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory)
            throw new IOException($"Unexpected file type in the LeanSteady asset cache at '{path}'.");
    }

    // Synchronize each archive independently. A separate lease serializes cold Wasmtime compilation.
    public static async Task<FileStream> LockAsync(string directory, string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureDirectory(directory);
        string path = Path.Combine(directory, $".aspire-{name}.lock");
        CheckEntry(path, directory: false);
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, options);
            }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33 or 35)
            {
                try
                {
                    await Task.Delay(150, timeout.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException($"Timed out waiting for the LeanSteady cache lock at '{path}'.", exception);
                }
            }
        }
    }
}
