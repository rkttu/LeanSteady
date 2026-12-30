internal static class PreparedRunner
{
    private const string Executable = "RedisGuest.exe";
    private const string Pointer = "runner.json";

    public static async Task<string> ResolveAsync(string artifacts, CancellationToken cancellationToken)
    {
        var receipt = await ArtifactFiles.ReadJsonAsync<Receipt>(Path.Combine(artifacts, Pointer), cancellationToken);
        return await VerifyAsync(artifacts, receipt, cancellationToken)
            ?? throw new InvalidDataException($"Missing or changed RedisGuest executable in '{artifacts}'. Run the sample Prepare.ps1 script.");
    }

    public static async Task InstallAsync(string artifacts, string publishedDirectory, CancellationToken cancellationToken)
    {
        var files = await HashFilesAsync(publishedDirectory, cancellationToken);
        if (!files.ContainsKey(Executable) || !files.ContainsKey("RedisGuest.dll"))
            throw new InvalidDataException("The publish output must contain the Windows RedisGuest apphost and assembly.");

        string pointer = Path.Combine(artifacts, Pointer);
        var existing = await ArtifactFiles.ReadJsonAsync<Receipt>(pointer, cancellationToken);
        if (existing?.Files is { } installed && SameFiles(files, installed) &&
            await VerifyAsync(artifacts, existing, cancellationToken) is string reused)
        {
            Console.WriteLine($"Reused {reused}.");
            return;
        }

        string generation = Guid.NewGuid().ToString("N");
        string destination = Path.Combine(artifacts, "runner", generation);
        Directory.CreateDirectory(destination);
        foreach (string path in files.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string target = Path.Combine(destination, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var source = File.OpenRead(Path.Combine(publishedDirectory, path));
            await using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(output, cancellationToken);
        }
        if (!SameFiles(files, await HashFilesAsync(destination, cancellationToken)))
            throw new IOException("RedisGuest publish files changed while copying.");
        await ArtifactFiles.WriteJsonAsync(pointer, new Receipt(generation, files), cancellationToken);
        Console.WriteLine($"Published {Path.Combine(destination, Executable)}.");
    }

    private static async Task<string?> VerifyAsync(string artifacts, Receipt? receipt, CancellationToken cancellationToken)
    {
        if (receipt?.Files is null || !Guid.TryParseExact(receipt.Generation, "N", out _) ||
            !receipt.Files.ContainsKey(Executable) || !receipt.Files.ContainsKey("RedisGuest.dll"))
            return null;
        string directory = Path.Combine(artifacts, "runner", receipt.Generation);
        if (!Directory.Exists(directory)) return null;
        return SameFiles(receipt.Files, await HashFilesAsync(directory, cancellationToken))
            ? Path.Combine(directory, Executable) : null;
    }

    private static bool SameFiles(Dictionary<string, string> left, Dictionary<string, string> right) =>
        left.Count == right.Count && left.All(file => right.TryGetValue(file.Key, out string? hash) && hash == file.Value);

    private static async Task<Dictionary<string, string>> HashFilesAsync(string directory, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        // A local publish should contain only ordinary files and directories.
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(directory));
        while (pending.TryPop(out DirectoryInfo? folder))
        {
            RejectReparsePoint(folder);
            foreach (FileSystemInfo entry in folder.EnumerateFileSystemInfos())
            {
                RejectReparsePoint(entry);
                if (entry is DirectoryInfo child)
                    pending.Push(child);
                else
                    files.Add(Path.GetRelativePath(directory, entry.FullName),
                        await ArtifactFiles.HashAsync(entry.FullName, cancellationToken));
            }
        }
        return files;
    }

    private static void RejectReparsePoint(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"A RedisGuest publish cannot contain a reparse point: '{entry.FullName}'.");
    }

    private sealed record Receipt(string Generation, Dictionary<string, string> Files);
}
