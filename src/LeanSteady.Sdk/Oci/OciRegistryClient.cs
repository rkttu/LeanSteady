using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace LeanSteady.Sdk.Oci;

/// <summary>Resolves and pulls public Docker Hub Linux ARM64 images into a SHA-256 cache.</summary>
/// <remarks>The cache directory must be under the caller's control. Share the client across pulls and dispose it when finished.</remarks>
public sealed class OciRegistryClient : IDisposable
{
    private static readonly string ManifestAccept = string.Join(", ", OciFormats.IndexTypes.Concat(OciFormats.ManifestTypes));
    private const string Registry = "https://registry-1.docker.io";
    private const int MaximumRedirects = 5;
    private readonly HttpClient _http;
    private readonly string _cache;

    /// <summary>Creates a client using the specified local cache directory.</summary>
    public OciRegistryClient(string cacheDirectory) : this(cacheDirectory, new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    {
    }

    internal OciRegistryClient(string cacheDirectory, HttpMessageHandler handler)
    {
        _cache = Path.Combine(Path.GetFullPath(cacheDirectory), "sha256");
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Resolves a Docker Hub tag or digest to a verified Linux ARM64 manifest descriptor.</summary>
    /// <remarks>Use <see cref="PullAsync"/> to fetch the resulting pin's configuration and layers.</remarks>
    public async Task<OciImagePin> ResolveAsync(string reference, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var remote = DockerHubReference.Parse(reference);
        var pull = new Pull(this, remote, offline: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var response = await pull.GetAsync($"manifests/{remote.Selector}", timeout).ConfigureAwait(false);
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        byte[] body = await OciFormats.ReadBoundedAsync(source, "Docker Hub image index or manifest", timeout.Token, timeout)
            .ConfigureAwait(false);

        bool hasDigestHeader = response.Headers.TryGetValues("Docker-Content-Digest", out var values);
        string? headerDigest = hasDigestHeader && values!.Take(2).ToArray() is [var singleDigest] ? singleDigest : null;
        string? digest = remote.Digest ?? headerDigest;
        if (digest is null || !OciFormats.IsDigest(digest) || (hasDigestHeader && headerDigest != digest) ||
            !OciFormats.MatchesDigest(SHA256.HashData(body), digest))
            throw new InvalidDataException("Docker-Content-Digest is missing or does not match the requested or received manifest.");
        var index = new OciDescriptor(digest, body.Length, response.Content.Headers.ContentType?.MediaType ?? "");
        OciFormats.ValidateDescriptor(index, OciFormats.ImageTypes, OciFormats.JsonLimit, "resolved image index or manifest");
        using var document = ParseManifest(body, index, "image index or manifest");
        var manifest = OciFormats.IndexTypes.Contains(index.MediaType)
            ? OciFormats.SelectManifest(document.RootElement) : index;

        string destination = CachePath(index, offline: false);
        if (!await CacheMatchesAsync(destination, index, null, cancellationToken).ConfigureAwait(false))
        {
            await InstallAsync(destination, index, (file, token) => file.WriteAsync(body, token).AsTask(),
                cancellationToken).ConfigureAwait(false);
        }
        return new OciImagePin(remote.Canonical, index, manifest);
    }

    /// <summary>Pulls a pinned image, verifying all cache objects before reuse and replacing corrupt objects online.</summary>
    /// <remarks>Offline pulls issue no network requests. The archive merger separately verifies uncompressed layer diff IDs.</remarks>
    public async Task<OciImage> PullAsync(OciImagePin pin, bool offline = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pin);
        cancellationToken.ThrowIfCancellationRequested();
        var remote = pin.Validate();
        var pull = new Pull(this, remote, offline);
        var (config, layers) = await ReadManifestAsync(pull, pin, cancellationToken).ConfigureAwait(false);
        var (_, configBytes) = await pull.FetchAsync("blobs", config, capture: true, cancellationToken).ConfigureAwait(false);
        using var configDocument = OciFormats.ParseObject(configBytes!, "ARM64 image config");
        var diffIds = ReadDiffIds(configDocument.RootElement, layers.Length);
        var runtime = ReadRuntimeConfig(OciFormats.Property(configDocument.RootElement, "config"));
        var paths = new OciImageLayer[layers.Length];
        for (int i = 0; i < layers.Length; i++)
        {
            var (path, _) = await pull.FetchAsync("blobs", layers[i], capture: false, cancellationToken).ConfigureAwait(false);
            paths[i] = new OciImageLayer(layers[i], path, diffIds[i]);
        }

        return new OciImage(pin, config, configDocument.RootElement.Clone(), runtime, paths,
            pull.CacheHits, pull.Downloads, pull.DownloadBytes);
    }

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();

    internal async Task<(string Id, long Size)> DescribeLocalAsync(OciImagePin pin, CancellationToken cancellationToken)
    {
        var pull = new Pull(this, pin.Validate(), offline: true);
        var (config, layers) = await ReadManifestAsync(pull, pin, cancellationToken).ConfigureAwait(false);
        return (config.Digest, config.Size + layers.Sum(layer => layer.Size));
    }

    private static async Task<(OciDescriptor Config, OciDescriptor[] Layers)> ReadManifestAsync(Pull pull, OciImagePin pin,
        CancellationToken cancellationToken)
    {
        if (OciFormats.IndexTypes.Contains(pin.Index.MediaType))
        {
            var (_, indexBytes) = await pull.FetchAsync("manifests", pin.Index, capture: true, cancellationToken)
                .ConfigureAwait(false);
            using var index = ParseManifest(indexBytes!, pin.Index, "image index");
            if (OciFormats.SelectManifest(index.RootElement) != pin.Manifest)
                throw new InvalidDataException($"ARM64 manifest does not match the pin for {pin.Reference}.");
        }

        var (_, manifestBytes) = await pull.FetchAsync("manifests", pin.Manifest, capture: true, cancellationToken)
            .ConfigureAwait(false);
        using var manifest = ParseManifest(manifestBytes!, pin.Manifest, "ARM64 manifest");
        var config = OciFormats.ParseDescriptor(OciFormats.Property(manifest.RootElement, "config"),
            OciFormats.ConfigTypes, OciFormats.JsonLimit, "image config");
        var layerList = OciFormats.Property(manifest.RootElement, "layers");
        if (layerList.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Image manifest has no layer list.");
        var layers = new OciDescriptor[layerList.GetArrayLength()];
        int indexInList = 0;
        foreach (var element in layerList.EnumerateArray())
        {
            layers[indexInList] = OciFormats.ParseDescriptor(element, OciFormats.LayerTypes, OciFormats.LayerLimit,
                $"layer {indexInList + 1}");
            indexInList++;
        }
        return (config, layers);
    }

    private static JsonDocument ParseManifest(byte[] body, OciDescriptor descriptor, string name)
    {
        var document = OciFormats.ParseObject(body, name);
        var mediaType = OciFormats.Property(document.RootElement, "mediaType");
        if (OciFormats.IsVersion(document.RootElement, 2) &&
            (mediaType.ValueKind == JsonValueKind.Undefined ||
             mediaType.ValueKind == JsonValueKind.String && mediaType.GetString() == descriptor.MediaType))
            return document;
        document.Dispose();
        throw new InvalidDataException($"Unsupported manifest format for {name}.");
    }

    private static string[] ReadDiffIds(JsonElement config, int layerCount)
    {
        if (!OciFormats.IsLinuxArm64(config))
            throw new InvalidDataException("Image config does not identify Linux ARM64/v8.");
        var rootfs = OciFormats.Property(config, "rootfs");
        if (OciFormats.StringProperty(rootfs, "type") != "layers")
            throw new InvalidDataException("Image config has no layered rootfs.");
        var entries = OciFormats.Property(rootfs, "diff_ids");
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() != layerCount)
            throw new InvalidDataException("Image config diff IDs do not match the layer list.");

        var diffIds = new string[layerCount];
        int index = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            string? digest = entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;
            if (!OciFormats.IsDigest(digest))
                throw new InvalidDataException($"Invalid config diff ID for layer {index + 1}.");
            diffIds[index++] = digest!;
        }
        return diffIds;
    }

    private static OciRuntimeConfig ReadRuntimeConfig(JsonElement config)
    {
        if (config.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined))
            throw new InvalidDataException("Expected an object for the OCI runtime config.");
        return new OciRuntimeConfig(ReadList("Entrypoint"), ReadList("Cmd"), ReadList("Env"),
            ReadString("WorkingDir"), ReadString("User"), ReadString("StopSignal"));

        string ReadString(string property)
        {
            var value = OciFormats.Property(config, property);
            return value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                JsonValueKind.String => value.GetString()!,
                _ => throw new InvalidDataException($"Expected a string for OCI runtime config {property}."),
            };
        }

        IReadOnlyList<string> ReadList(string property)
        {
            var value = OciFormats.Property(config, property);
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return Array.Empty<string>();
            if (value.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"Expected a string array for OCI runtime config {property}.");
            var entries = new string[value.GetArrayLength()];
            int index = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException($"Expected a string entry in OCI runtime config {property}.");
                entries[index++] = item.GetString()!;
            }
            return Array.AsReadOnly(entries);
        }
    }

    private string CachePath(OciDescriptor descriptor, bool offline)
    {
        if (!offline)
            Directory.CreateDirectory(_cache);
        try
        {
            if ((File.GetAttributes(_cache) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The sha256 cache directory must not be a symbolic link or reparse point.");
        }
        catch (FileNotFoundException) when (offline) { }
        catch (DirectoryNotFoundException) when (offline) { }
        return Path.Combine(_cache, descriptor.Digest[7..]);
    }

    private static async Task<bool> CacheMatchesAsync(string path, OciDescriptor descriptor, Stream? capture,
        CancellationToken cancellationToken)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return false;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return stream.Length == descriptor.Size && await VerifyAndCopyAsync(stream, descriptor, null, capture, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static async Task<bool> VerifyAndCopyAsync(Stream source, OciDescriptor descriptor, Stream? destination,
        Stream? capture, CancellationToken cancellationToken, CancellationTokenSource? idleTimeout = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long remaining = descriptor.Size;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                idleTimeout?.CancelAfter(OciFormats.NetworkIdleTimeout);
                int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining + 1)),
                    cancellationToken).ConfigureAwait(false);
                if (count == 0)
                    return remaining == 0 && OciFormats.MatchesDigest(hash.GetHashAndReset(), descriptor.Digest);
                remaining -= count;
                if (remaining < 0)
                    return false;
                hash.AppendData(buffer, 0, count);
                if (destination is not null)
                    await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                capture?.Write(buffer, 0, count);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task InstallAsync(string destination, OciDescriptor descriptor,
        Func<FileStream, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        string temporary = OciFormats.TemporaryPath(destination);
        try
        {
            await using (var file = OciFormats.CreateTemporary(temporary))
                await write(file, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            try { File.Move(temporary, destination, overwrite: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A concurrent pull can publish the same verified content before this rename.
                if (!await CacheMatchesAsync(destination, descriptor, null, cancellationToken).ConfigureAwait(false))
                    throw;
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private async Task<HttpResponseMessage> GetHttpsAsync(Uri uri, string? bearer, string endpoint,
        CancellationTokenSource idleTimeout, bool allowTokenRefresh = false)
    {
        bool acceptManifests = bearer is not null;
        for (int redirects = 0; ; redirects++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Host.Length == 0)
                throw new InvalidDataException("Docker Hub redirected to a non-HTTPS or credential-bearing URL.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (bearer is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (acceptManifests)
                request.Headers.Accept.ParseAdd(ManifestAccept);
            idleTimeout.CancelAfter(OciFormats.NetworkIdleTimeout);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idleTimeout.Token)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode ||
                (allowTokenRefresh && bearer is not null && response.StatusCode == HttpStatusCode.Unauthorized))
                return response;

            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                    throw new HttpRequestException($"Docker Hub HTTP {(int)response.StatusCode} for {endpoint}.",
                        null, response.StatusCode);
                if (redirects == MaximumRedirects || response.Headers.Location is not { } location ||
                    !Uri.TryCreate(uri, location, out var target))
                    throw new InvalidDataException($"Docker Hub returned an invalid or excessive redirect for {endpoint}.");
                // The pull token is scoped to Docker Hub. No redirect receives caller credentials.
                uri = target;
                bearer = null;
            }
        }
    }

    private sealed class Pull(OciRegistryClient client, DockerHubReference reference, bool offline)
    {
        private string? _token;
        internal int CacheHits { get; private set; }
        internal int Downloads { get; private set; }
        internal long DownloadBytes { get; private set; }

        internal async Task<HttpResponseMessage> GetAsync(string endpoint, CancellationTokenSource idleTimeout)
        {
            var uri = new Uri($"{Registry}/v2/{reference.Repository}/{endpoint}");
            _token ??= await RequestTokenAsync(idleTimeout).ConfigureAwait(false);
            var response = await client.GetHttpsAsync(uri, _token, endpoint, idleTimeout, allowTokenRefresh: true)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
                return response;

            response.Dispose();
            _token = await RequestTokenAsync(idleTimeout).ConfigureAwait(false);
            return await client.GetHttpsAsync(uri, _token, endpoint, idleTimeout).ConfigureAwait(false);
        }

        private async Task<string> RequestTokenAsync(CancellationTokenSource idleTimeout)
        {
            idleTimeout.Token.ThrowIfCancellationRequested();
            string scope = Uri.EscapeDataString($"repository:{reference.Repository}:pull");
            var auth = new Uri($"https://auth.docker.io/token?service=registry.docker.io&scope={scope}");
            using var response = await client.GetHttpsAsync(auth, null, "pull token", idleTimeout).ConfigureAwait(false);
            await using var source = await response.Content.ReadAsStreamAsync(idleTimeout.Token).ConfigureAwait(false);
            byte[] bytes = await OciFormats.ReadBoundedAsync(source, "Docker Hub token", idleTimeout.Token, idleTimeout)
                .ConfigureAwait(false);
            using var document = OciFormats.ParseObject(bytes, "Docker Hub token");
            string? token = OciFormats.StringProperty(document.RootElement, "token");
            if (string.IsNullOrWhiteSpace(token) || token.Any(character => char.IsWhiteSpace(character) ||
                char.IsControl(character) || !char.IsAscii(character)))
                throw new InvalidDataException("Docker Hub did not return a valid pull token.");
            return token;
        }

        internal async Task<(string Path, byte[]? Body)> FetchAsync(string category, OciDescriptor descriptor,
            bool capture, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = client.CachePath(descriptor, offline);
            using var content = capture ? new MemoryStream((int)descriptor.Size) : null;
            if (await CacheMatchesAsync(path, descriptor, content, cancellationToken).ConfigureAwait(false))
            {
                CacheHits++;
                return (path, content?.ToArray());
            }
            if (offline)
                throw new InvalidDataException($"Missing or corrupt cache entry for {reference.Repository} {descriptor.Digest}.");

            content?.SetLength(0);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var response = await GetAsync($"{category}/{descriptor.Digest}", timeout).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is { } length && length != descriptor.Size)
                throw new InvalidDataException($"Size mismatch for {descriptor.Digest}.");
            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await InstallAsync(path, descriptor, async (file, token) =>
            {
                if (!await VerifyAndCopyAsync(source, descriptor, file, content, token, timeout).ConfigureAwait(false))
                    throw new InvalidDataException($"Size or SHA-256 mismatch for {descriptor.Digest}.");
            }, timeout.Token).ConfigureAwait(false);
            Downloads++;
            DownloadBytes += descriptor.Size;
            return (path, content?.ToArray());
        }
    }
}
