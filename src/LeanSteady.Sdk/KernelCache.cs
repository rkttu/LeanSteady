using System.Globalization;
using System.Text;
using Wasmtime;

internal static class KernelCache
{
    public static bool Configure(Config config, string artifactDirectory, IEnumerable<MountOption> mounts, Action<string> report)
    {
        string? configPath = null;
        try
        {
            string cacheDirectory = Path.Combine(ResolveDirectory(artifactDirectory), "wasmtime-cache");
            if (mounts.Any(mount => !mount.ReadOnly && Overlaps(cacheDirectory, ResolveDirectory(mount.Source))))
            {
                // A writable export must not expose native code that the host may later load.
                report("Wasmtime disk cache skipped because it overlaps a writable guest mount.");
                return false;
            }
            if (new DirectoryInfo(cacheDirectory).LinkTarget is not null)
            {
                report("Wasmtime disk cache skipped because its directory is a link.");
                return false;
            }

            configPath = Path.GetTempFileName();
            File.WriteAllText(configPath, $"[cache]\ndirectory = {QuoteToml(cacheDirectory)}\n");
            config.WithCacheConfig(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WasmtimeException or EntryPointNotFoundException)
        {
            report($"Wasmtime disk cache unavailable: {ex.Message}");
            return false;
        }
        finally
        {
            if (configPath is not null)
            {
                try
                {
                    File.Delete(configPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    report($"Could not remove the temporary Wasmtime cache configuration: {ex.Message}");
                }
            }
        }

        report("Wasmtime disk cache enabled.");
        return true;
    }

    private static string ResolveDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Parent is not { } parent) return directory.FullName;

        var entry = new DirectoryInfo(Path.Combine(ResolveDirectory(parent.FullName), directory.Name));
        return entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? entry.FullName;
    }

    private static bool Overlaps(string first, string second) => Contains(first, second) || Contains(second, first);

    private static bool Contains(string directory, string path)
    {
        string relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string QuoteToml(string path)
    {
        var result = new StringBuilder(path.Length + 2).Append('"');
        foreach (char character in path)
        {
            if (character is '\\' or '"') result.Append('\\').Append(character);
            else if (char.IsControl(character)) result.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
            else result.Append(character);
        }
        return result.Append('"').ToString();
    }
}
