using System.Formats.Tar;
using System.Security.Cryptography;

internal static class TarParity
{
    internal static async Task<Summary> CompareAsync(string baselinePath, string candidatePath)
    {
        var baseline = await ReadAsync(baselinePath);
        var candidate = await ReadAsync(candidatePath);
        foreach (var name in baseline.Keys.Union(candidate.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!baseline.TryGetValue(name, out var expected))
                throw new InvalidDataException($"Extra candidate member: {name}.");
            if (!candidate.TryGetValue(name, out var actual))
                throw new InvalidDataException($"Missing candidate member: {name}.");
            if (expected != actual)
                throw new InvalidDataException($"Member differs: {name}. Baseline {expected}; candidate {actual}.");
        }

        return new Summary(baseline.Count,
            baseline.Values.Count(entry => entry.Type == TarEntryType.RegularFile),
            baseline.Values.Count(entry => entry.Type == TarEntryType.Directory),
            baseline.Values.Count(entry => entry.Type == TarEntryType.SymbolicLink),
            baseline.Values.Count(entry => entry.Type == TarEntryType.HardLink),
            baseline.Values.Sum(entry => entry.Length));
    }

    internal static async Task<Dictionary<string, Member>> ReadAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        using var reader = new TarReader(stream);
        var members = new Dictionary<string, Member>(StringComparer.Ordinal);
        while (await reader.GetNextEntryAsync() is { } entry)
        {
            var name = entry.Name.TrimEnd('/');
            if (name.StartsWith("./", StringComparison.Ordinal))
                name = name[2..];
            var type = entry.EntryType == TarEntryType.V7RegularFile ? TarEntryType.RegularFile : entry.EntryType;
            string? sha256 = null;
            if (type == TarEntryType.RegularFile)
                sha256 = Convert.ToHexStringLower(entry.DataStream is { } data
                    ? await SHA256.HashDataAsync(data)
                    : SHA256.HashData([]));

            var member = new Member(type, entry.Mode, unchecked((uint)entry.Uid), unchecked((uint)entry.Gid),
                entry.ModificationTime.ToUnixTimeSeconds(), entry.LinkName, entry.Length, sha256);
            if (!members.TryAdd(name, member))
                throw new InvalidDataException($"Duplicate archive member: {name}.");
        }

        return members;
    }

    internal sealed record Member(TarEntryType Type, UnixFileMode Mode, uint Uid, uint Gid,
        long Mtime, string Link, long Length, string? Sha256);

    internal sealed record Summary(int Members, int RegularFiles, int Directories, int SymbolicLinks,
        int HardLinks, long RegularFileBytes);
}
