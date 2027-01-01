using System.Security.Cryptography;
using System.Text;

namespace LeanSteady.Sdk.Oci;

/// <summary>Reports a local image reference, configuration digest, and combined layer and configuration byte size.</summary>
public sealed record OciLocalImage(string Reference, string Repository, string? Tag, string? Digest, string ManifestDigest,
    string Id, long Size);

/// <summary>Keeps verified Docker Hub images and their local references under a caller-controlled directory.</summary>
public sealed class OciImageStore : IDisposable
{
    private readonly string _references;
    private readonly OciRegistryClient _registry;

    /// <summary>Opens the image store. Its SHA-256 objects can be shared with the OCI registry client.</summary>
    public OciImageStore(string cacheDirectory) : this(cacheDirectory, new OciRegistryClient(cacheDirectory)) { }

    internal OciImageStore(string cacheDirectory, OciRegistryClient registry)
    {
        _references = Path.Combine(Path.GetFullPath(cacheDirectory), "references");
        _registry = registry;
    }

    /// <summary>Resolves the current remote reference, verifies its image, and publishes the local reference.</summary>
    public async Task<OciImage> PullAsync(string reference, CancellationToken cancellationToken = default)
    {
        var pin = await _registry.ResolveAsync(reference, cancellationToken).ConfigureAwait(false);
        var image = await _registry.PullAsync(pin, cancellationToken: cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_references);
        CheckReferencesDirectory();
        // Each reference has its own atomic replacement, so independent pulls cannot overwrite each other's entries.
        await OciImagePin.SaveAsync(ReferencePath(pin.Reference), new Dictionary<string, OciImagePin> { [pin.Reference] = pin },
            cancellationToken).ConfigureAwait(false);
        return image;
    }

    /// <summary>Loads a local reference, repairing missing objects by digest or pulling the reference on a cache miss.</summary>
    public Task<OciImage> GetAsync(string reference, CancellationToken cancellationToken = default) =>
        GetAsync(reference, offline: false, cancellationToken);

    /// <summary>Loads and verifies an image with an option to disable registry requests.</summary>
    public async Task<OciImage> GetAsync(string reference, bool offline, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var remote = DockerHubReference.Parse(reference);
        if (CheckReferencesDirectory())
        {
            var pin = await ReadReferenceAsync(ReferencePath(remote.Canonical), cancellationToken).ConfigureAwait(false);
            if (pin is null && remote.Digest is not null)
                pin = await FindLocalDigestAsync(remote, cancellationToken).ConfigureAwait(false);
            if (pin is not null)
                return await _registry.PullAsync(pin, offline, cancellationToken).ConfigureAwait(false);
        }

        if (offline)
            throw new InvalidDataException($"Image {remote.Canonical} is unavailable in the local cache.");
        return await PullAsync(remote.Canonical, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists local references and derives inventory metadata from their verified cached manifests without contacting the registry.</summary>
    public async Task<IReadOnlyList<OciLocalImage>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var images = new List<OciLocalImage>();
        if (CheckReferencesDirectory())
        {
            foreach (string path in Directory.EnumerateFiles(_references, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pin = await ReadReferenceAsync(path, cancellationToken).ConfigureAwait(false);
                if (pin is null)
                    continue;
                var reference = DockerHubReference.Parse(pin.Reference);
                var (id, size) = await _registry.DescribeLocalAsync(pin, cancellationToken).ConfigureAwait(false);
                images.Add(new OciLocalImage(pin.Reference, $"docker.io/{reference.Repository}", reference.Tag, reference.Digest,
                    pin.Manifest.Digest, id, size));
            }
        }
        images.Sort((left, right) => StringComparer.Ordinal.Compare(left.Reference, right.Reference));
        return images.AsReadOnly();
    }

    /// <inheritdoc/>
    public void Dispose() => _registry.Dispose();

    private async Task<OciImagePin?> FindLocalDigestAsync(DockerHubReference reference, CancellationToken cancellationToken)
    {
        foreach (string path in Directory.EnumerateFiles(_references, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pin = await ReadReferenceAsync(path, cancellationToken).ConfigureAwait(false);
            if (pin is null || DockerHubReference.Parse(pin.Reference).Repository != reference.Repository)
                continue;
            if (pin.Index.Digest == reference.Digest)
                return pin with { Reference = reference.Canonical };
            if (pin.Manifest.Digest == reference.Digest)
                return new OciImagePin(reference.Canonical, pin.Manifest, pin.Manifest);
        }
        return null;
    }

    private bool CheckReferencesDirectory()
    {
        try
        {
            if ((File.GetAttributes(_references) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) !=
                FileAttributes.Directory)
                throw new IOException("The image references directory must be a regular directory.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private async Task<OciImagePin?> ReadReferenceAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("An image reference must be a regular file.");
            var entries = await OciImagePin.LoadAsync(path, cancellationToken).ConfigureAwait(false);
            if (entries.Count != 1)
                throw new InvalidDataException("An image reference file must contain one local reference.");
            var (alias, pin) = entries.Single();
            if (alias != pin.Reference || DockerHubReference.Parse(pin.Reference).Canonical != pin.Reference ||
                !string.Equals(ReferencePath(pin.Reference), path, StringComparison.Ordinal))
                throw new InvalidDataException("The image reference file does not match its canonical reference.");
            return pin;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private string ReferencePath(string canonical) =>
        Path.Combine(_references, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))) + ".json");
}
