using System.Text.Json;
using System.Text.RegularExpressions;

namespace LeanSteady.Sdk.Oci;

internal sealed partial record DockerHubReference(string Repository, string? Tag, string? Digest)
{
    internal string Canonical => Digest is null ? $"docker.io/{Repository}:{Tag}" : $"docker.io/{Repository}@{Digest}";
    internal string Selector => Digest ?? Tag!;

    // Validate the components before composing registry and token URLs.
    [GeneratedRegex(@"\A(?<repo>[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*)(?::(?<tag>[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}))?(?:@(?<digest>sha256:[0-9a-f]{64}))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ReferencePattern();

    internal static DockerHubReference Parse(string? reference)
    {
        if (reference is not null && reference.Length <= 480)
        {
            int slash = reference.IndexOf('/');
            if (slash >= 0)
            {
                var prefix = reference[..slash];
                if (prefix is "docker.io" or "index.docker.io" or "registry-1.docker.io")
                    reference = reference[(slash + 1)..];
                else if (prefix.Contains('.') || prefix.Contains(':') || prefix == "localhost")
                    throw new InvalidDataException("Expected a Docker Hub reference. Other registries are unsupported.");
            }

            var match = ReferencePattern().Match(reference);
            if (match.Success)
            {
                string repository = match.Groups["repo"].Value;
                if (!repository.Contains('/'))
                    repository = "library/" + repository;
                if (repository.Length <= 255)
                {
                    var digest = match.Groups["digest"];
                    var tag = match.Groups["tag"];
                    return digest.Success ? new DockerHubReference(repository, null, digest.Value)
                        : new DockerHubReference(repository, tag.Success ? tag.Value : "latest", null);
                }
            }
        }
        throw new InvalidDataException("Expected a Docker Hub reference such as alpine, namespace/image:tag, or image@sha256:<digest>.");
    }
}

internal static class OciFormats
{
    internal const int JsonLimit = 8 * 1024 * 1024;
    internal const long LayerLimit = 1024L * 1024 * 1024;
    internal static readonly TimeSpan NetworkIdleTimeout = TimeSpan.FromSeconds(45);
    internal const string OciIndex = "application/vnd.oci.image.index.v1+json";
    internal const string DockerIndex = "application/vnd.docker.distribution.manifest.list.v2+json";
    internal const string OciManifest = "application/vnd.oci.image.manifest.v1+json";
    internal const string DockerManifest = "application/vnd.docker.distribution.manifest.v2+json";
    internal const string OciConfig = "application/vnd.oci.image.config.v1+json";
    internal const string DockerConfig = "application/vnd.docker.container.image.v1+json";
    internal const string OciLayerTar = "application/vnd.oci.image.layer.v1.tar";
    internal const string OciLayerGzip = "application/vnd.oci.image.layer.v1.tar+gzip";
    internal const string DockerLayerGzip = "application/vnd.docker.image.rootfs.diff.tar.gzip";

    internal static IReadOnlySet<string> IndexTypes { get; } = new HashSet<string>(StringComparer.Ordinal)
        { OciIndex, DockerIndex };
    internal static IReadOnlySet<string> ManifestTypes { get; } = new HashSet<string>(StringComparer.Ordinal)
        { OciManifest, DockerManifest };
    internal static IReadOnlySet<string> ImageTypes { get; } = new HashSet<string>(IndexTypes.Concat(ManifestTypes), StringComparer.Ordinal);
    internal static IReadOnlySet<string> ConfigTypes { get; } = new HashSet<string>(StringComparer.Ordinal)
        { OciConfig, DockerConfig };
    internal static IReadOnlySet<string> LayerTypes { get; } = new HashSet<string>(StringComparer.Ordinal)
        { OciLayerTar, OciLayerGzip, DockerLayerGzip };

    internal static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    internal static string? StringProperty(JsonElement element, string name)
    {
        var property = Property(element, name);
        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    internal static bool IsVersion(JsonElement element, int version)
    {
        var property = Property(element, "schemaVersion");
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out int value) && value == version;
    }

    internal static bool IsDigest(string? digest)
    {
        if (digest is not { Length: 71 } || !digest.StartsWith("sha256:", StringComparison.Ordinal))
            return false;
        foreach (char character in digest.AsSpan(7))
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    internal static bool MatchesDigest(ReadOnlySpan<byte> hash, string expected) =>
        expected.AsSpan(7).SequenceEqual(Convert.ToHexStringLower(hash));

    internal static OciDescriptor ParseDescriptor(JsonElement element, IReadOnlySet<string> mediaTypes, long limit,
        string name)
    {
        var size = Property(element, "size");
        var descriptor = new OciDescriptor(StringProperty(element, "digest") ?? "",
            size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out long value) ? value : 0,
            StringProperty(element, "mediaType") ?? "");
        ValidateDescriptor(descriptor, mediaTypes, limit, name);
        return descriptor;
    }

    internal static void ValidateDescriptor(OciDescriptor? descriptor, IReadOnlySet<string> types, long limit, string name)
    {
        if (descriptor is null || !IsDigest(descriptor.Digest) || descriptor.Size <= 0 || descriptor.Size > limit ||
            !types.Contains(descriptor.MediaType))
            throw new InvalidDataException($"Invalid digest, size, or unsupported media type for {name}.");
    }

    internal static OciDescriptor SelectManifest(JsonElement index)
    {
        var manifests = Property(index, "manifests");
        if (manifests.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Image index has no manifest list.");

        int count = 0;
        JsonElement selected = default;
        foreach (var manifest in manifests.EnumerateArray())
        {
            if (!IsLinuxArm64(Property(manifest, "platform")))
                continue;
            count++;
            selected = manifest;
        }
        if (count != 1)
            throw new InvalidDataException($"Expected one Linux ARM64/v8 image, found {count}.");
        return ParseDescriptor(selected, ManifestTypes, JsonLimit, "ARM64 manifest");
    }

    internal static bool IsLinuxArm64(JsonElement element)
    {
        var variant = Property(element, "variant");
        return StringProperty(element, "os") == "linux" && StringProperty(element, "architecture") == "arm64" &&
            (variant.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
                variant.ValueKind == JsonValueKind.String && variant.GetString() == "v8");
    }

    internal static JsonDocument ParseObject(byte[] bytes, string name)
    {
        JsonDocument document;
        var contents = bytes.AsMemory(bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
        try { document = JsonDocument.Parse(contents); }
        catch (JsonException error) { throw new InvalidDataException($"Invalid JSON in {name}.", error); }
        if (document.RootElement.ValueKind == JsonValueKind.Object)
            return document;
        document.Dispose();
        throw new InvalidDataException($"Expected a JSON object in {name}.");
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, string name, CancellationToken cancellationToken,
        CancellationTokenSource? idleTimeout = null)
    {
        using var contents = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            idleTimeout?.CancelAfter(NetworkIdleTimeout);
            int count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length,
                JsonLimit + 1 - contents.Length)), cancellationToken).ConfigureAwait(false);
            if (count == 0)
                return contents.ToArray();
            if (contents.Length + count > JsonLimit)
                throw new InvalidDataException($"The {name} exceeds the JSON size limit.");
            contents.Write(buffer, 0, count);
        }
    }

    internal static string TemporaryPath(string destination) => destination + "." + Guid.NewGuid().ToString("N") + ".part";

    internal static FileStream CreateTemporary(string path) => new(path, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
}
