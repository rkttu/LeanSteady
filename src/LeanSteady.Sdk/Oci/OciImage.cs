using System.Collections.ObjectModel;
using System.Text.Json;

namespace LeanSteady.Sdk.Oci;

/// <summary>Identifies an OCI object by its SHA-256 digest, byte size, and media type.</summary>
public sealed record OciDescriptor(string Digest, long Size, string MediaType);

/// <summary>Fixes a Docker Hub reference to its resolved descriptor and Linux ARM64 manifest.</summary>
/// <remarks>For a single-manifest reference, <c>Index</c> and <c>Manifest</c> contain the same descriptor.</remarks>
public sealed record OciImagePin(string Reference, OciDescriptor Index, OciDescriptor Manifest)
{
    /// <summary>Loads a schema version 1 pin file, keyed by the caller's image aliases.</summary>
    public static async Task<IReadOnlyDictionary<string, OciImagePin>> LoadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] bytes = await OciFormats.ReadBoundedAsync(file, "pin file", cancellationToken).ConfigureAwait(false);
        using var document = OciFormats.ParseObject(bytes, "pin file");
        var root = document.RootElement;
        var images = OciFormats.Property(root, "images");
        if (!OciFormats.IsVersion(root, 1) || images.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Unsupported pin file format.");

        var pins = new Dictionary<string, OciImagePin>(StringComparer.Ordinal);
        foreach (var entry in images.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reference = OciFormats.StringProperty(entry.Value, "reference");
            if (reference is null || entry.Name.Length == 0)
                throw new InvalidDataException($"Pin file has no valid entry for '{entry.Name}'.");

            var index = OciFormats.ParseDescriptor(OciFormats.Property(entry.Value, "index"),
                OciFormats.ImageTypes, OciFormats.JsonLimit, "pinned index or manifest");
            var manifest = OciFormats.ParseDescriptor(OciFormats.Property(entry.Value, "manifest"),
                OciFormats.ManifestTypes, OciFormats.JsonLimit, "pinned manifest");
            var pin = new OciImagePin(reference, index, manifest);
            pin.Validate();
            if (!pins.TryAdd(entry.Name, pin))
                throw new InvalidDataException($"Duplicate image alias '{entry.Name}' in pin file.");
        }

        return new ReadOnlyDictionary<string, OciImagePin>(pins);
    }

    /// <summary>Atomically saves schema version 1 pins under the caller's image aliases.</summary>
    public static async Task SaveAsync(string path, IReadOnlyDictionary<string, OciImagePin> pins,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pins);
        cancellationToken.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = OciFormats.TemporaryPath(path);
        try
        {
            await using (var file = OciFormats.CreateTemporary(temporary))
            {
                using var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", 1);
                writer.WriteStartObject("images");
                foreach (var (alias, pin) in pins)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (alias.Length == 0)
                        throw new InvalidDataException("An image alias cannot be empty.");
                    pin.Validate();
                    writer.WriteStartObject(alias);
                    writer.WriteString("reference", pin.Reference);
                    WriteDescriptor(writer, "index", pin.Index);
                    WriteDescriptor(writer, "manifest", pin.Manifest);
                    writer.WriteEndObject();
                    if (writer.BytesCommitted + writer.BytesPending > OciFormats.JsonLimit)
                        throw new InvalidDataException("The pin file exceeds the JSON size limit.");
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                await file.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
                if (file.Length > OciFormats.JsonLimit)
                    throw new InvalidDataException("The pin file exceeds the JSON size limit.");
            }
            for (int attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporary, path, overwrite: true);
                    break;
                }
                catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 10 &&
                    error.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070020) or unchecked((int)0x80070021))
                {
                    // Windows can briefly deny a replacement while a concurrent reader or writer releases the destination.
                    await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal DockerHubReference Validate()
    {
        var reference = DockerHubReference.Parse(Reference);
        OciFormats.ValidateDescriptor(Index, OciFormats.ImageTypes, OciFormats.JsonLimit, "pinned index or manifest");
        OciFormats.ValidateDescriptor(Manifest, OciFormats.ManifestTypes, OciFormats.JsonLimit, "pinned manifest");
        if (reference.Digest is not null && reference.Digest != Index.Digest)
            throw new InvalidDataException("The resolved descriptor does not match the requested digest.");
        if (OciFormats.ManifestTypes.Contains(Index.MediaType) && Index != Manifest)
            throw new InvalidDataException("A single-manifest reference must use the same descriptor for both objects.");
        return reference;
    }

    private static void WriteDescriptor(Utf8JsonWriter writer, string property, OciDescriptor descriptor)
    {
        writer.WriteStartObject(property);
        writer.WriteString("digest", descriptor.Digest);
        writer.WriteNumber("size", descriptor.Size);
        writer.WriteString("mediaType", descriptor.MediaType);
        writer.WriteEndObject();
    }
}

/// <summary>Locates a verified layer blob and identifies its uncompressed tar stream.</summary>
public sealed record OciImageLayer(OciDescriptor Descriptor, string Path, string DiffId);

/// <summary>Provides the image's original process settings, including ordered arguments and environment.</summary>
public sealed record OciRuntimeConfig(
    IReadOnlyList<string> Entrypoint,
    IReadOnlyList<string> Cmd,
    IReadOnlyList<string> Env,
    string WorkingDir,
    string User,
    string StopSignal);

/// <summary>Describes a resolved and verified image and reports registry cache use for this pull.</summary>
public sealed class OciImage
{
    internal OciImage(OciImagePin pin, OciDescriptor config, JsonElement configDocument,
        OciRuntimeConfig runtimeConfig, OciImageLayer[] layers, int cacheHits, int downloads, long downloadBytes)
    {
        Pin = pin;
        Config = config;
        ConfigDocument = configDocument;
        RuntimeConfig = runtimeConfig;
        Layers = Array.AsReadOnly(layers);
        CacheHits = cacheHits;
        Downloads = downloads;
        DownloadBytes = downloadBytes;
    }

    /// <summary>Gets the fixed image index and manifest descriptors.</summary>
    public OciImagePin Pin { get; }

    /// <summary>Gets the canonical Docker Hub reference.</summary>
    public string Reference => Pin.Reference;

    /// <summary>Gets the verified descriptor resolved by the reference, which may be the image index or manifest.</summary>
    public OciDescriptor Index => Pin.Index;

    /// <summary>Gets the verified Linux ARM64 manifest descriptor.</summary>
    public OciDescriptor Manifest => Pin.Manifest;

    /// <summary>Gets the verified image configuration descriptor.</summary>
    public OciDescriptor Config { get; }

    /// <summary>Gets the complete verified image configuration JSON.</summary>
    public JsonElement ConfigDocument { get; }

    /// <summary>Gets the original OCI process settings. Unspecified settings are empty.</summary>
    public OciRuntimeConfig RuntimeConfig { get; }

    /// <summary>Gets the verified layer blobs in base-to-top manifest order.</summary>
    public IReadOnlyList<OciImageLayer> Layers { get; }

    /// <summary>Gets the number of objects revalidated and reused from disk.</summary>
    public int CacheHits { get; }

    /// <summary>Gets the number of verified objects downloaded during the pull.</summary>
    public int Downloads { get; }

    /// <summary>Gets the total verified object payload bytes downloaded during the pull.</summary>
    public long DownloadBytes { get; }
}
