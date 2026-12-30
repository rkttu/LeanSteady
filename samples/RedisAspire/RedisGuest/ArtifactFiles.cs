using System.Security.Cryptography;
using System.Text.Json;

internal static class ArtifactFiles
{
    public static FileStream OpenLock(string directory, bool write)
    {
        if (write) Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, ".redis-prepare.lock");
        if (!write && !File.Exists(path))
            throw new InvalidDataException($"Missing prepared artifacts in '{directory}'. Run the sample Prepare.ps1 script.");
        return new FileStream(path,
            write ? FileMode.OpenOrCreate : FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read,
            write ? FileShare.None : FileShare.Read);
    }

    public static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
    }

    public static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        try
        {
            await using var file = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<T>(file, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    public static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = File.Create(temporary))
                await JsonSerializer.SerializeAsync(file, value, cancellationToken: cancellationToken);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
