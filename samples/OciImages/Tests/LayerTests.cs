using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LeanSteady.Sdk.Oci;

internal static class LayerTests
{
    private const string RawMediaType = "application/vnd.oci.image.layer.v1.tar";
    private const string GzipMediaType = RawMediaType + "+gzip";
    private static readonly DateTimeOffset TestMtime = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    internal static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return (nameof(WhiteoutsHideOnlyLowerEntriesAndKeepMetadata), WhiteoutsHideOnlyLowerEntriesAndKeepMetadata);
        yield return (nameof(HardLinksKeepInodeAfterSourceChanges), HardLinksKeepInodeAfterSourceChanges);
        yield return (nameof(SymlinksSurviveAndTypeChangesRemoveChildren), SymlinksSurviveAndTypeChangesRemoveChildren);
        yield return (nameof(SymlinkAncestorLeavesPreviousOutputAndHostFilesUntouched), SymlinkAncestorLeavesPreviousOutputAndHostFilesUntouched);
        yield return (nameof(RejectsUnsafePathsCollisionsAndUnsupportedTypes), RejectsUnsafePathsCollisionsAndUnsupportedTypes);
        yield return (nameof(RejectsWrongDiffIdAndTruncatedGzip), RejectsWrongDiffIdAndTruncatedGzip);
        yield return (nameof(ConcatenatedGzipMembersAndPadding), ConcatenatedGzipMembersAndPadding);
        yield return (nameof(PaddedGzipUsesBlockReadsAndValidatesTrailers), PaddedGzipUsesBlockReadsAndValidatesTrailers);
        yield return (nameof(RejectsInvalidTarTerminatorAndOversizedMetadata), RejectsInvalidTarTerminatorAndOversizedMetadata);
        yield return (nameof(RejectsCyclesAndHardLinksToDirectories), RejectsCyclesAndHardLinksToDirectories);
        yield return (nameof(RootOpaqueKeepsSameLayerEntries), RootOpaqueKeepsSameLayerEntries);
        yield return (nameof(PreservesGnuLongNamesAndTargets), PreservesGnuLongNamesAndTargets);
        yield return (nameof(RejectsExtendedAttributesAndAcls), RejectsExtendedAttributesAndAcls);
        yield return (nameof(RejectsChangedBlobAndMediaTypeMismatch), RejectsChangedBlobAndMediaTypeMismatch);
        yield return (nameof(CancellationAndEmptyInputKeepPriorArchive), CancellationAndEmptyInputKeepPriorArchive);
        yield return (nameof(ParityChecksContentAndMetadata), ParityChecksContentAndMetadata);
    }

    private static async Task WhiteoutsHideOnlyLowerEntriesAndKeepMetadata()
    {
        using var fixture = new Fixture();
        var lower = fixture.Layer(
            Entry("etc/hidden", "lower"), Entry("etc/recreated", "lower"),
            Entry("etc/visible", "keep"), Entry("cache/nested/old", "old"));
        var upper = fixture.RawLayer(Entry("etc/recreated", "upper"), Entry("etc/.wh.hidden"),
            Entry("etc/.wh.recreated"), Entry("cache/new", "new", mode: 0xDE8, uid: 1001, gid: 1234),
            Entry("cache/.wh..wh..opq"), Entry("cache", type: TarEntryType.Directory, mode: 0x3F8, uid: 7, gid: 9));

        var archive = await fixture.Merge(lower, upper);
        Check.SequenceEqual(new[] { ".", "cache", "cache/new", "etc", "etc/recreated", "etc/visible" }, archive.Keys);
        Check.Equal(DigestText("upper"), archive["etc/recreated"].Sha256);
        Check.Equal(DigestText("keep"), archive["etc/visible"].Sha256);
        Check.Equal(DigestText("new"), archive["cache/new"].Sha256);
        Check.Equal(((UnixFileMode)0x3F8, 7u, 9u), (archive["cache"].Mode, archive["cache"].Uid, archive["cache"].Gid));
        Check.Equal(((UnixFileMode)0xDE8, 1001u, 1234u), (archive["cache/new"].Mode, archive["cache/new"].Uid, archive["cache/new"].Gid));
        Check.Equal(TestMtime.ToUnixTimeSeconds(), archive["cache/new"].Mtime);
    }

    private static async Task HardLinksKeepInodeAfterSourceChanges()
    {
        using var fixture = new Fixture();
        var lower = fixture.Layer(
            Entry("dir/alias-2", type: TarEntryType.HardLink, link: "./dir/original"),
            Entry("dir/original", "old", uid: 42),
            Entry("dir/alias-1", type: TarEntryType.HardLink, link: "dir/original"),
            Entry("removed", "content"), Entry("also-kept", type: TarEntryType.HardLink, link: "removed"));
        var upper = fixture.Layer(Entry("dir/original", "new"), Entry(".wh.removed"));

        var archive = await fixture.Merge(lower, upper);
        Check.Equal(DigestText("old"), archive["dir/alias-1"].Sha256);
        Check.Equal(42u, archive["dir/alias-1"].Uid);
        Check.Equal(TarEntryType.HardLink, archive["dir/alias-2"].Type);
        Check.Equal("dir/alias-1", archive["dir/alias-2"].Link);
        Check.Equal(DigestText("new"), archive["dir/original"].Sha256);
        Check.Equal(DigestText("content"), archive["also-kept"].Sha256);
        Check.True(!archive.ContainsKey("removed"));
    }

    private static async Task SymlinksSurviveAndTypeChangesRemoveChildren()
    {
        using var fixture = new Fixture();
        var lower = fixture.Layer(Entry("replace/old", "old"), Entry("real", type: TarEntryType.SymbolicLink, link: "/guest/only"));
        var upper = fixture.Layer(Entry("real/file", "new"),
            Entry("replace", type: TarEntryType.SymbolicLink, link: "../guest-only"),
            Entry("real", type: TarEntryType.Directory, mode: 0x1ED),
            Entry("guest-link", type: TarEntryType.SymbolicLink, link: "/guest/absolute"));

        var archive = await fixture.Merge(lower, upper);
        Check.Equal("../guest-only", archive["replace"].Link);
        Check.Equal("/guest/absolute", archive["guest-link"].Link);
        Check.Equal(DigestText("new"), archive["real/file"].Sha256);
        Check.True(!archive.ContainsKey("replace/old"));
        Check.True(!Directory.Exists(Path.Combine(fixture.Root, "guest")));
    }

    private static async Task SymlinkAncestorLeavesPreviousOutputAndHostFilesUntouched()
    {
        using var fixture = new Fixture();
        var outside = Path.Combine(fixture.Root, "untouched.txt");
        await File.WriteAllTextAsync(outside, "unchanged");
        var lower = fixture.Layer(Entry("escape", type: TarEntryType.SymbolicLink, link: fixture.Root));
        var upper = fixture.Layer(Entry("escape/untouched.txt", "changed"));
        await File.WriteAllTextAsync(fixture.Destination, "previous archive");
        var initialFiles = fixture.Snapshot();

        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(lower, upper), "parent");
        Check.Equal("unchanged", await File.ReadAllTextAsync(outside));
        Check.Equal("previous archive", await File.ReadAllTextAsync(fixture.Destination));
        Check.SequenceEqual(initialFiles, fixture.Snapshot());
    }

    private static async Task RejectsUnsafePathsCollisionsAndUnsupportedTypes()
    {
        using var fixture = new Fixture();
        (TarEntry Entry, string Message)[] cases =
        [
            (Entry("../escape"), "path"),
            (Entry("/absolute"), "path"),
            (Entry("C:/drive"), "path"),
            (Entry(@"a\..\escape"), "path"),
            (Entry("busybox.unkernel-import"), "path"),
            (Entry("alias", type: TarEntryType.HardLink, link: "../escape"), "path"),
            (Entry("alias", type: TarEntryType.HardLink, link: "alias"), "hard link"),
            (Entry("alias", type: TarEntryType.HardLink, link: "missing"), "target"),
            (Entry("bad", type: TarEntryType.CharacterDevice), "unsupported"),
            (Entry("pipe", type: TarEntryType.Fifo), "unsupported"),
            (Entry(".wh..."), "whiteout"),
            (Entry(".wh.payload", "bytes"), "whiteout"),
        ];
        foreach (var (entry, message) in cases)
        {
            var layer = fixture.Layer(entry);
            await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(layer), message);
            Check.True(!File.Exists(fixture.Destination));
        }

        var duplicates = fixture.Layer(Entry("duplicate"), Entry("./duplicate"));
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(duplicates), "duplicate");
    }

    private static async Task RejectsWrongDiffIdAndTruncatedGzip()
    {
        using var fixture = new Fixture();
        var layer = fixture.Layer(Entry("data", "tagged"));
        var wrongDiffId = layer with { DiffId = "sha256:" + new string('0', 64) };
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(wrongDiffId), "diff ID");
        Check.True(!File.Exists(fixture.Destination));

        var compressed = await File.ReadAllBytesAsync(layer.Path);
        var truncated = fixture.Blob(compressed[..^5], GzipMediaType, layer.DiffId);
        var initialFiles = fixture.Snapshot();
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(truncated));
        Check.True(!File.Exists(fixture.Destination));
        Check.SequenceEqual(initialFiles, fixture.Snapshot());
    }

    private static async Task ConcatenatedGzipMembersAndPadding()
    {
        using var fixture = new Fixture();
        var raw = Fixture.Tar(Entry("split", "spans gzip members"));
        var first = Fixture.Gzip(raw.AsSpan(0, 701));
        var second = Fixture.Gzip(raw.AsSpan(701));
        var diffId = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(raw));
        foreach (byte[] payload in new byte[][] { [.. first, .. second], [.. first, 0, 0, .. second, 0, 0] })
        {
            var archive = await fixture.Merge(fixture.Blob(payload, GzipMediaType, diffId));
            Check.Equal(DigestText("spans gzip members"), archive["split"].Sha256);
        }

        second[^8] ^= 1;
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(fixture.Blob([.. first, .. second], GzipMediaType, diffId)));
    }

    private static async Task PaddedGzipUsesBlockReadsAndValidatesTrailers()
    {
        using var fixture = new Fixture();
        byte[] data = new byte[1024 * 1024];
        new Random(1).NextBytes(data);
        var first = Fixture.Gzip(data.AsSpan(0, 511_013));
        var second = Fixture.Gzip(data.AsSpan(511_013));
        byte[] padded = [.. first, 0, 0, .. second, 0];
        string path = Path.Combine(fixture.Root, "padded.gz");

        async Task Expand(byte[] payload, long budget)
        {
            await File.WriteAllBytesAsync(path, payload);
            using var source = new CountingFileStream(path);
            using var output = File.Create(fixture.Destination);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = await OciGzip.ExpandAsync(source, output, hash, budget, new byte[128 * 1024], CancellationToken.None);
            Check.Equal(data.LongLength, size);
            Check.SequenceEqual(SHA256.HashData(data), hash.GetHashAndReset());
            Check.True(source.SingleByteReads < 4096, $"Unexpected single-byte reads: {source.SingleByteReads}");
        }

        await Expand(padded, data.Length);
        Check.SequenceEqual(data, await File.ReadAllBytesAsync(fixture.Destination));
        await Check.ThrowsAsync<InvalidDataException>(() => Expand(padded, data.Length - 1), "expanded layer size");
        foreach (int offset in new[] { 8, 4 })
        {
            var damaged = (byte[])second.Clone();
            damaged[^offset] ^= 1;
            await Check.ThrowsAsync<InvalidDataException>(() => Expand([.. first, 0, .. damaged], data.Length), "checksum or size");
        }
        await Check.ThrowsAsync<EndOfStreamException>(() => Expand(padded[..^3], data.Length));
    }

    private sealed class CountingFileStream(string path) : FileStream(path, FileMode.Open, FileAccess.Read)
    {
        internal int SingleByteReads { get; private set; }

        public override int ReadByte()
        {
            SingleByteReads++;
            return base.ReadByte();
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 1)
                SingleByteReads++;
            return base.Read(buffer);
        }
    }

    private static async Task RejectsInvalidTarTerminatorAndOversizedMetadata()
    {
        using var fixture = new Fixture();
        var raw = Fixture.Tar(Entry("valid", "file"));
        var invalidTerminator = raw.ToArray();
        invalidTerminator[1024] = 1;
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(fixture.RawBlob(invalidTerminator)));
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(fixture.RawBlob(raw[..^512])));
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(fixture.RawBlob([.. raw, 1])));

        var member = new PaxTarEntry(TarEntryType.RegularFile, "valid", [new("comment", new string('a', 1024 * 1024))]);
        var huge = fixture.Layer(member);
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(huge), "metadata");
    }

    private static async Task RejectsCyclesAndHardLinksToDirectories()
    {
        using var fixture = new Fixture();
        var cyclic = fixture.Layer(Entry("a", type: TarEntryType.HardLink, link: "b"), Entry("b", type: TarEntryType.HardLink, link: "a"));
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(cyclic), "cyclic");
        var directory = fixture.Layer(Entry("a", type: TarEntryType.Directory), Entry("b", type: TarEntryType.HardLink, link: "a"));
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(directory), "target");
    }

    private static async Task RootOpaqueKeepsSameLayerEntries()
    {
        using var fixture = new Fixture();
        var lower = fixture.Layer(Entry(".", type: TarEntryType.Directory, mode: 0x1C0, uid: 30), Entry("old/file", "old"));
        var upper = fixture.Layer(Entry("new/file", "new"), Entry(".wh..wh..opq"));
        var archive = await fixture.Merge(lower, upper);
        Check.SequenceEqual(new[] { ".", "new", "new/file" }, archive.Keys);
        Check.Equal(30u, archive["."].Uid);
        Check.Equal(DigestText("new"), archive["new/file"].Sha256);
    }

    private static async Task PreservesGnuLongNamesAndTargets()
    {
        using var fixture = new Fixture();
        var file = "folder/" + new string('a', 150) + "-한글";
        var target = "/some/" + new string('b', 150) + "-한글";
        var layer = fixture.Layer(Entry(file, "bytes"), Entry("symbol", type: TarEntryType.SymbolicLink, link: target),
            Entry("a-alias", type: TarEntryType.HardLink, link: "symbol"));
        var archive = await fixture.Merge(layer);
        Check.Equal(DigestText("bytes"), archive[file].Sha256);
        Check.Equal(TarEntryType.SymbolicLink, archive["a-alias"].Type);
        Check.Equal(target, archive["a-alias"].Link);
        Check.Equal(TarEntryType.HardLink, archive["symbol"].Type);
        Check.Equal("a-alias", archive["symbol"].Link);
    }

    private static async Task RejectsExtendedAttributesAndAcls()
    {
        using var fixture = new Fixture();
        foreach (var key in new[] { "SCHILY.xattr.user.note", "LIBARCHIVE.xattr.user.note", "SCHILY.acl.access", "GNU.sparse.size" })
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "test", [new(key, "1")]);
            await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(fixture.Layer(entry)), "unsupported");
        }
    }

    private static async Task RejectsChangedBlobAndMediaTypeMismatch()
    {
        using var fixture = new Fixture();
        var layer = fixture.Layer(Entry("data", "text"));
        var badType = layer with { Descriptor = layer.Descriptor with { MediaType = RawMediaType } };
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(badType));

        var data = await File.ReadAllBytesAsync(layer.Path);
        File.WriteAllBytes(layer.Path, new byte[data.Length]);
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge(layer));
        Check.True(!File.Exists(fixture.Destination));
    }

    private static async Task CancellationAndEmptyInputKeepPriorArchive()
    {
        using var fixture = new Fixture();
        var layer = fixture.Layer(Entry("data", "text"));
        await File.WriteAllTextAsync(fixture.Destination, "prior");
        var initialFiles = fixture.Snapshot();

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Check.ThrowsAsync<OperationCanceledException>(() => OciLayerMerger.MergeAsync([layer], fixture.Destination, cancellation.Token));
        await Check.ThrowsAsync<InvalidDataException>(() => fixture.Merge());
        Check.Equal("prior", await File.ReadAllTextAsync(fixture.Destination));
        Check.SequenceEqual(initialFiles, fixture.Snapshot());
    }

    private static async Task ParityChecksContentAndMetadata()
    {
        using var fixture = new Fixture();
        var baseline = fixture.RawLayer(Entry("data", "test", uid: 4));
        var same = fixture.RawLayer(Entry("data", "test", uid: 4));
        var contentDiffers = fixture.RawLayer(Entry("data", "rest", uid: 4));
        var metadataDiffers = fixture.RawLayer(Entry("data", "test", uid: 5));

        var stats = await TarParity.CompareAsync(baseline.Path, same.Path);
        Check.Equal(1, stats.Members);
        Check.Equal(4L, stats.RegularFileBytes);
        await Check.ThrowsAsync<InvalidDataException>(() => TarParity.CompareAsync(baseline.Path, contentDiffers.Path), "data");
        await Check.ThrowsAsync<InvalidDataException>(() => TarParity.CompareAsync(baseline.Path, metadataDiffers.Path), "data");
    }

    internal static TarEntry Entry(string name, string data = "", TarEntryType type = TarEntryType.RegularFile,
        string? link = null, int mode = 0x1A4, int uid = 0, int gid = 0)
    {
        var entry = new GnuTarEntry(type, name)
        {
            Mode = (UnixFileMode)mode,
            Uid = uid,
            Gid = gid,
            ModificationTime = TestMtime,
        };
        if (link is not null)
            entry.LinkName = link;
        if (type == TarEntryType.RegularFile)
            entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(data));
        return entry;
    }

    private static string DigestText(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory _directory = new();
        private int _blobCount;

        internal string Root => _directory.Path;
        internal string Destination => Path.Combine(Root, "guest.tar");

        internal OciImageLayer Blob(byte[] blob, string mediaType, string diffId)
        {
            var path = Path.Combine(Root, $"{++_blobCount}.blob");
            File.WriteAllBytes(path, blob);
            return new OciImageLayer(new OciDescriptor(Digest(blob), blob.Length, mediaType), path, diffId);
        }

        internal OciImageLayer RawBlob(byte[] tar) => Blob(tar, RawMediaType, Digest(tar));

        internal OciImageLayer RawLayer(params TarEntry[] entries) => RawBlob(Tar(entries));

        internal OciImageLayer Layer(params TarEntry[] entries)
        {
            var content = Tar(entries);
            return Blob(Gzip(content), GzipMediaType, Digest(content));
        }

        internal static byte[] Gzip(ReadOnlySpan<byte> content)
        {
            using var output = new MemoryStream();
            using (var compressor = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                compressor.Write(content);
            return output.ToArray();
        }

        internal static byte[] Tar(params TarEntry[] entries)
        {
            using var output = new MemoryStream();
            using (var writer = new TarWriter(output, leaveOpen: true))
                foreach (var entry in entries)
                    writer.WriteEntry(entry);
            return output.ToArray();
        }

        internal async Task<Dictionary<string, TarParity.Member>> Merge(params OciImageLayer[] layers)
        {
            await OciLayerMerger.MergeAsync(layers, Destination);
            return await TarParity.ReadAsync(Destination);
        }

        internal string[] Snapshot() => Directory.EnumerateFileSystemEntries(Root).Order(StringComparer.Ordinal).ToArray();

        public void Dispose() => _directory.Dispose();

        private static string Digest(byte[] content) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(content));
    }
}
