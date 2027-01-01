using System.Buffers;
using System.Security.Cryptography;

namespace LeanSteady.Sdk.Oci;

/// <summary>Applies OCI image layers and emits a Linux root filesystem tar archive.</summary>
public static class OciLayerMerger
{
    private const long MaximumExpandedSize = 2L * 1024 * 1024 * 1024;
    private const int MaximumEntries = 200_000;
    private const int BufferSize = 128 * 1024;
    private const string ImportTool = "busybox.unkernel-import";
    private static readonly SearchValues<char> InvalidPathCharacters = SearchValues.Create("\\:\0\r\n");
    private static readonly SearchValues<char> InvalidLinkCharacters = SearchValues.Create("\0\r\n");

    /// <summary>Verifies and merges layers in their provided order, replacing the output only on success.</summary>
    /// <param name="layers">Ordered image layers, starting with the base layer.</param>
    /// <param name="outputPath">Destination tar file. Its parent directory must exist.</param>
    /// <param name="cancellationToken">Token that cancels verification or archive creation.</param>
    /// <exception cref="InvalidDataException">A layer is corrupt, unsafe, or uses an unsupported format.</exception>
    public static async Task MergeAsync(IReadOnlyList<OciImageLayer> layers, string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        cancellationToken.ThrowIfCancellationRequested();
        if (layers.Count == 0)
            throw new InvalidDataException("Image contains no layers.");

        string destination = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(destination)!;
        var nodes = new Dictionary<string, Inode>(StringComparer.Ordinal)
        {
            ["."] = Inode.Directory(".")
        };
        var paths = new SortedSet<string>(nodes.Keys, StringComparer.Ordinal);
        var expandedLayers = new List<FileStream>();
        int remainingEntries = MaximumEntries;
        long remainingBytes = MaximumExpandedSize;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            for (int index = 0; index < layers.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                OciImageLayer layer = layers[index];
                try
                {
                    var expanded = new FileStream(TemporaryPath(directory), FileMode.CreateNew, FileAccess.ReadWrite,
                        FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                    expandedLayers.Add(expanded);
                    remainingBytes -= await ExpandAsync(layer, expanded, remainingBytes, buffer, cancellationToken)
                        .ConfigureAwait(false);
                    expanded.Position = 0;
                    remainingEntries -= ApplyLayer(expanded, nodes, paths, remainingEntries, cancellationToken);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    throw new InvalidDataException($"Layer {index + 1} ({Path.GetFileName(layer.Path)}): {ex.Message}", ex);
                }
            }

            string temporary = TemporaryPath(directory);
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                                 FileShare.None, BufferSize, FileOptions.Asynchronous))
                {
                    await WriteArchiveAsync(nodes, paths, output, buffer, cancellationToken).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        finally
        {
            foreach (FileStream expanded in expandedLayers)
                expanded.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string TemporaryPath(string directory) => Path.Combine(directory, $".oci-{Guid.NewGuid():N}.part");

    private static async Task<long> ExpandAsync(OciImageLayer layer, FileStream output, long byteBudget,
        byte[] buffer, CancellationToken cancellationToken)
    {
        OciDescriptor descriptor = layer.Descriptor;
        OciFormats.ValidateDescriptor(descriptor, OciFormats.LayerTypes, OciFormats.LayerLimit, "layer");
        if (!OciFormats.IsDigest(layer.DiffId))
            throw new InvalidDataException("Invalid layer diff ID.");
        bool gzip = descriptor.MediaType != OciFormats.OciLayerTar;

        await using var source = new FileStream(layer.Path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length != descriptor.Size)
            throw new InvalidDataException("Layer size does not match the descriptor.");
        if (!OciFormats.MatchesDigest(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false), descriptor.Digest)
            || source.Position != descriptor.Size)
            throw new InvalidDataException("Layer size or SHA-256 does not match the descriptor.");
        source.Position = 0;

        using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long expandedSize = gzip
            ? await OciGzip.ExpandAsync(source, output, checksum, byteBudget, buffer, cancellationToken).ConfigureAwait(false)
            : await CopyExpandedAsync(source, output, checksum, byteBudget, buffer, cancellationToken).ConfigureAwait(false);
        if (!OciFormats.MatchesDigest(checksum.GetHashAndReset(), layer.DiffId))
            throw new InvalidDataException("Uncompressed layer diff ID mismatch.");
        return expandedSize;
    }

    private static async Task<long> CopyExpandedAsync(Stream source, Stream output, IncrementalHash checksum,
        long byteBudget, byte[] buffer, CancellationToken cancellationToken)
    {
        long size = 0;
        while (true)
        {
            int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return size;
            size += read;
            if (size > byteBudget)
                throw new InvalidDataException("Image exceeds the maximum expanded layer size.");
            checksum.AppendData(buffer.AsSpan(0, read));
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private static int ApplyLayer(FileStream archive, Dictionary<string, Inode> nodes, SortedSet<string> paths,
        int entryBudget, CancellationToken cancellationToken)
    {
        var additions = new List<OciTarRecord>();
        var whiteouts = new HashSet<string>(StringComparer.Ordinal);
        var opaque = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (OciTarRecord member in OciTar.Read(archive, cancellationToken))
        {
            string path = NormalizePath(member.Name);
            if (!seen.Add(path))
                throw new InvalidDataException($"Duplicate layer path '{path}'.");
            if (seen.Count > entryBudget)
                throw new InvalidDataException("Image exceeds the maximum layer entry count.");

            int separator = path.LastIndexOf('/');
            string leaf = path[(separator + 1)..];
            if (leaf.StartsWith(".wh.", StringComparison.Ordinal))
            {
                if (member.Type != OciTar.RegularFile || member.Size != 0)
                    throw new InvalidDataException($"Invalid whiteout record '{path}'.");
                if (leaf == ".wh..wh..opq")
                    opaque.Add(separator < 0 ? "." : path[..separator]);
                else
                {
                    string target = leaf[4..];
                    if (target is "" or "." or ".." or ImportTool)
                        throw new InvalidDataException($"Invalid whiteout name '{leaf}'.");
                    whiteouts.Add(path[..(separator + 1)] + target);
                }
                continue;
            }

            if (path == "." && member.Type != OciTar.Directory)
                throw new InvalidDataException("The archive root must be a directory.");
            if (member.Type == OciTar.SymbolicLink &&
                (member.LinkName.Length == 0 || member.LinkName.AsSpan().ContainsAny(InvalidLinkCharacters)))
                throw new InvalidDataException($"Invalid symbolic link target for '{path}'.");
            additions.Add(member with { Name = path });
        }

        // Whiteouts only hide lower-layer entries, regardless of same-layer record order.
        foreach (string target in whiteouts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            nodes.Remove(target);
            paths.Remove(target);
            RemoveChildren(target, nodes, paths, cancellationToken);
        }
        foreach (string target in opaque)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RemoveChildren(target, nodes, paths, cancellationToken);
        }

        var blockedParents = new HashSet<string>(
            additions.Where(member => member.Type != OciTar.Directory).Select(member => member.Name), StringComparer.Ordinal);
        foreach (OciTarRecord member in additions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string parent in Parents(member.Name))
            {
                if (blockedParents.Contains(parent))
                    throw InvalidParent(member.Name, parent);
            }
        }

        // Explicit directories can replace a lower-layer file or link before their children are applied.
        IEnumerable<OciTarRecord> ordered = additions.Where(member => member.Type == OciTar.Directory)
            .OrderBy(member => member.Name.Count(c => c == '/'))
            .Concat(additions.Where(member => member.Type != OciTar.Directory));
        var unresolved = new List<string>();
        foreach (OciTarRecord member in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = member.Name;
            foreach (string parent in Parents(path))
            {
                if (!nodes.TryGetValue(parent, out Inode? ancestor))
                {
                    nodes[parent] = Inode.Directory(parent);
                    paths.Add(parent);
                }
                else if (ancestor.Member.Type != OciTar.Directory)
                    throw InvalidParent(path, parent);
            }

            if (member.Type != OciTar.Directory && nodes.TryGetValue(path, out Inode? previous) &&
                previous.Member.Type == OciTar.Directory)
                RemoveChildren(path, nodes, paths, cancellationToken);
            if (member.Type == OciTar.HardLink)
            {
                string target = NormalizePath(member.LinkName);
                if (path == target)
                    throw new InvalidDataException($"Self-referential hard link '{path}'.");
                if (nodes.TryGetValue(target, out Inode? inode) && inode.Member.Type != OciTar.HardLink)
                    nodes[path] = CheckLinkTarget(path, inode);
                else
                {
                    nodes[path] = new Inode(member with { LinkName = target }, archive);
                    unresolved.Add(path);
                }
            }
            else
                nodes[path] = new Inode(member, archive);
            paths.Add(path);
            if (nodes.Count - 1 > MaximumEntries)
                throw new InvalidDataException("Image exceeds the maximum merged entry count.");
        }

        foreach (string path in unresolved)
            ResolveLink(path, nodes, cancellationToken);
        return seen.Count;
    }

    private static InvalidDataException InvalidParent(string path, string parent) =>
        new($"Layer entry '{path}' has a non-directory parent '{parent}'.");

    private static string NormalizePath(string name)
    {
        if (name.Length == 0 || name[0] == '/' || name.AsSpan().ContainsAny(InvalidPathCharacters))
            throw new InvalidDataException($"Invalid member path '{name}'.");
        string[] parts = name.Split('/').Where(part => part is not ("" or ".")).ToArray();
        if (parts.Length > 128 || Array.Exists(parts, part => part is ".." or ImportTool))
            throw new InvalidDataException($"Invalid member path '{name}'.");
        return parts.Length == 0 ? "." : string.Join('/', parts);
    }

    private static IEnumerable<string> Parents(string path)
    {
        for (int index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1))
            yield return path[..index];
    }

    private static void RemoveChildren(string path, Dictionary<string, Inode> nodes, SortedSet<string> paths,
        CancellationToken cancellationToken)
    {
        // The ordinal range from "path/" to "path0" includes every descendant.
        string end = path + "0";
        string[] children = path == "."
            ? paths.Where(candidate => candidate != ".").ToArray()
            : paths.GetViewBetween(path + "/", end).Where(candidate => candidate != end).ToArray();
        foreach (string child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            nodes.Remove(child);
            paths.Remove(child);
        }
    }

    private static Inode CheckLinkTarget(string path, Inode inode) =>
        inode.Member.Type is OciTar.RegularFile or OciTar.SymbolicLink
            ? inode
            : throw new InvalidDataException($"Hard link '{path}' does not target a file or symbolic link.");

    private static void ResolveLink(string path, Dictionary<string, Inode> nodes, CancellationToken cancellationToken)
    {
        var chain = new HashSet<string>(StringComparer.Ordinal);
        string current = path;
        while (nodes.TryGetValue(current, out Inode? inode))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (inode.Member.Type != OciTar.HardLink)
            {
                if (chain.Count > 0)
                {
                    CheckLinkTarget(path, inode);
                    foreach (string link in chain)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        nodes[link] = inode;
                    }
                }
                return;
            }
            if (!chain.Add(current))
                throw new InvalidDataException($"Cyclic hard link '{path}'.");
            current = inode.Member.LinkName;
        }
        throw new InvalidDataException($"Hard link '{path}' has missing target '{current}'.");
    }

    private static async Task WriteArchiveAsync(Dictionary<string, Inode> nodes, SortedSet<string> paths,
        FileStream output, byte[] buffer, CancellationToken cancellationToken)
    {
        var emitted = new Dictionary<Inode, string>();
        foreach (string path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Inode inode = nodes[path];
            OciTarRecord entry = inode.Member;
            if (emitted.TryGetValue(inode, out string? target))
                OciTar.WriteHeader(output, entry with { Name = path, Type = OciTar.HardLink, LinkName = target, Size = 0 });
            else
            {
                OciTar.WriteHeader(output, entry with { Name = path });
                if (entry.Type == OciTar.RegularFile)
                {
                    FileStream source = inode.Archive!;
                    source.Position = entry.Offset;
                    long remaining = entry.Size;
                    while (remaining > 0)
                    {
                        int count = (int)Math.Min(remaining, buffer.Length);
                        await source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                        await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                        remaining -= count;
                    }
                    OciTar.WritePadding(output, entry.Size);
                }
                if (entry.Type is OciTar.RegularFile or OciTar.SymbolicLink)
                    emitted.Add(inode, path);
            }
        }
        OciTar.WriteEnd(output);
    }

    private sealed class Inode(OciTarRecord member, FileStream? archive)
    {
        internal OciTarRecord Member { get; } = member;
        internal FileStream? Archive { get; } = archive;

        internal static Inode Directory(string name) =>
            new(new OciTarRecord(name, OciTar.Directory, "", 493, 0, 0, 0, 0, 0), null);
    }
}
