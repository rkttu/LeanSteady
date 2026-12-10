using System.Security.Cryptography;
using System.Text.Json;

internal static class RootfsCatalog
{
    public sealed record Entry(string Id, string DisplayName, Uri Url, string FileName, string Sha256);

    public static async Task<bool> TryDownloadAsync(string distribution, string[] args)
    {
        if (args is not [var artifacts, "--download"])
            return false;

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        Console.WriteLine(await DownloadAsync(ReadEntry(distribution), artifacts, timeout.Token, Console.Error.WriteLine));
        return true;
    }

    public static IReadOnlyList<Entry> ListEntries()
    {
        var reader = ReadCatalog();
        var entries = new List<Entry>();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string id = reader.GetString()!;
            reader.Read();
            entries.Add(ReadEntry(ref reader, id));
        }

        if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            throw new JsonException("Expected a rootfs catalog object.");
        return entries;
    }

    public static async Task<string> DownloadAsync(Entry entry, string artifacts, CancellationToken cancellationToken,
        Action<string>? report = null)
    {
        string directory = Path.GetFullPath(Path.Combine(artifacts, "rootfs", entry.Id));
        string path = Path.Combine(directory, entry.FileName);
        if (await MatchesHashAsync(path, entry.Sha256, cancellationToken))
        {
            report?.Invoke($"Using verified {entry.FileName}.");
            return path;
        }

        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.download");
        try
        {
            report?.Invoke($"Downloading {entry.Url}");
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, entry.Url);
            if (entry.Url.Host == "registry-1.docker.io")
                request.Headers.Authorization = new("Bearer", await GetDockerHubTokenAsync(http, entry.Url, cancellationToken));

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using (var output = File.Create(temporary))
                await response.Content.CopyToAsync(output, cancellationToken);

            report?.Invoke($"Checking SHA-256 for {entry.FileName}.");
            if (!await MatchesHashAsync(temporary, entry.Sha256, cancellationToken))
                throw new InvalidDataException($"SHA-256 mismatch for {entry.Url}. Check the source and checksum in rootfs.json.");

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporary, path, overwrite: true);
            }
            catch (IOException)
            {
                if (!await MatchesHashAsync(path, entry.Sha256, cancellationToken))
                    throw;
            }

            return path;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static Utf8JsonReader ReadCatalog()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "rootfs.json");
        ReadOnlySpan<byte> json = File.ReadAllBytes(path);
        ReadOnlySpan<byte> utf8Bom = "\uFEFF"u8;
        if (json.StartsWith(utf8Bom))
            json = json[utf8Bom.Length..];
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"Expected a rootfs catalog object in {path}.");
        return reader;
    }

    private static Entry ReadEntry(string id)
    {
        var reader = ReadCatalog();
        if (!FindProperty(ref reader, id)) throw new JsonException($"Missing rootfs entry '{id}' in rootfs.json.");
        return ReadEntry(ref reader, id);
    }

    private static Entry ReadEntry(ref Utf8JsonReader reader, string id)
    {
        if (reader.TokenType != JsonTokenType.StartObject || id.Length == 0 ||
            !id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            throw new JsonException($"Invalid rootfs entry '{id}' in rootfs.json.");

        string? displayName = null;
        string? url = null;
        string? fileName = null;
        string? sha256 = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string property = reader.GetString()!;
            reader.Read();
            switch (property)
            {
                case "displayName": displayName = reader.GetString(); break;
                case "url": url = reader.GetString(); break;
                case "fileName": fileName = reader.GetString(); break;
                case "sha256": sha256 = reader.GetString(); break;
                default: reader.Skip(); break;
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." ||
            fileName.Contains('/') || fileName.Contains('\\') || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit))
            throw new JsonException($"Rootfs entry '{id}' in rootfs.json needs an HTTPS URL, a file name and a SHA-256 checksum.");

        return new Entry(id, string.IsNullOrWhiteSpace(displayName) ? id : displayName, uri, fileName, sha256);
    }

    private static async Task<string> GetDockerHubTokenAsync(HttpClient http, Uri blobUrl, CancellationToken cancellationToken)
    {
        string path = blobUrl.AbsolutePath;
        const string prefix = "/v2/";
        int repositoryEnd = path.LastIndexOf("/blobs/", StringComparison.Ordinal);
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || repositoryEnd <= prefix.Length)
            throw new JsonException($"Expected a Docker Hub blob URL in rootfs.json: {blobUrl}");

        string repository = path[prefix.Length..repositoryEnd];
        string scope = Uri.EscapeDataString($"repository:{repository}:pull");
        byte[] json = await http.GetByteArrayAsync($"https://auth.docker.io/token?service=registry.docker.io&scope={scope}", cancellationToken);
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject || !FindProperty(ref reader, "token") ||
            reader.TokenType != JsonTokenType.String || reader.GetString() is not { Length: > 0 } token)
            throw new JsonException("Docker Hub returned no registry token.");

        return token;
    }

    private static bool FindProperty(ref Utf8JsonReader reader, string property)
    {
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool matches = reader.ValueTextEquals(property);
            if (!reader.Read())
                break;
            if (matches)
                return true;
            reader.Skip();
        }
        return false;
    }

    private static async Task<bool> MatchesHashAsync(string path, string expected, CancellationToken cancellationToken)
    {
        try
        {
            await using var input = File.OpenRead(path);
            byte[] hash = await SHA256.HashDataAsync(input, cancellationToken);
            return Convert.ToHexString(hash).Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }
}
