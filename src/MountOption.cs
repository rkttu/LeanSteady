using System.Text;

internal sealed record MountOption(string Source, string GuestPath, bool ReadOnly)
{
    private const string DefaultGuestPath = "/mnt/host";

    public static List<MountOption> Parse(ReadOnlySpan<string> args, out int used)
    {
        var mounts = new List<MountOption>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        used = 0;
        while (used < args.Length && args[used] == "--mount")
        {
            string source = ReadValue(args, ref used, "--mount");
            string? guestPath = null;
            bool readOnly = false;
            while (used < args.Length && args[used] is "--at" or "--read-only")
            {
                if (args[used] == "--at" && guestPath is null)
                {
                    guestPath = NormalizeGuestPath(ReadValue(args, ref used, "--at"));
                }
                else if (args[used] == "--read-only" && !readOnly)
                {
                    readOnly = true;
                    used++;
                }
                else
                {
                    throw new ArgumentException($"{args[used]} can be specified once per mount.");
                }
            }

            guestPath ??= DefaultGuestPath;
            if (!paths.Add(guestPath))
            {
                throw new ArgumentException($"Duplicate guest mount path: {guestPath}");
            }
            mounts.Add(new MountOption(source, guestPath, readOnly));
        }

        return mounts;
    }

    private static string ReadValue(ReadOnlySpan<string> args, ref int index, string option)
    {
        index++;
        if (index == args.Length || args[index].Length == 0 || args[index].StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Missing path after {option}.");
        }
        return args[index++];
    }

    private static string NormalizeGuestPath(string path)
    {
        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!path.StartsWith('/') || parts.Length == 0 || parts.Any(part => part is "." or "..") || path.Any(char.IsControl))
        {
            throw new ArgumentException("--at requires an absolute Linux directory path other than /, without dot segments or control characters.");
        }

        string normalized = "/" + string.Join('/', parts);
        // The bundled kwbox helper appends /.. in a 4096-byte buffer.
        if (Encoding.UTF8.GetByteCount(normalized) >= 4092)
        {
            throw new ArgumentException("The guest mount path is too long for kwbox.");
        }
        return normalized;
    }
}

internal sealed record DirectoryExport(HostDirectory Directory, bool ReadOnly);
