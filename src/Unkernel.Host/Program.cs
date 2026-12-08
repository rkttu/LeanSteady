using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using Unkernel.Sdk;
using Wasmtime;

const string Usage = """
    Usage: Unkernel.Host [--interactive [--debian [--image rootfs-image]] [--network] [--forward host-port:guest-port]... [--mount host-directory [--at guest-directory] [--read-only]]...] [artifact-directory]
           Unkernel.Host --prepare artifact-directory [bundle.zip]
           Unkernel.Host --ssh public-key-file [--port host-port] [--network] [artifact-directory]
           Unkernel.Host --test [artifact-directory]
           Unkernel.Host --verify [--skip-prepare] [artifact-directory]
    """;

try
{
    if (args is ["--help"])
    {
        Console.WriteLine(Usage);
        return 0;
    }

    if (args is ["--prepare", ..])
    {
        if (args.Length is < 2 or > 3) return UsageError();
        await UnkernelBundle.BuildAsync(args[1], args.Length == 3 ? args[2] : null, Console.WriteLine);
        return 0;
    }

    if (args is ["--test" or "--verify", ..])
    {
        bool smokeOnly = args[0] == "--test";
        bool skipPrepare = !smokeOnly && args.Length > 1 && args[1] == "--skip-prepare";
        if (!TryArtifactDirectory(args.AsSpan(skipPrepare ? 2 : 1), out string artifacts)) return UsageError();
        await HostVerification.RunAsync(artifacts, smokeOnly, prepare: !smokeOnly && !skipPrepare);
        return 0;
    }

    if (args is ["--ssh", ..])
    {
        if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal)) return UsageError();
        int sshOffset = 2;
        ushort port = 2222;
        if (sshOffset < args.Length && args[sshOffset] == "--port")
        {
            if (sshOffset + 1 >= args.Length ||
                !ushort.TryParse(args[sshOffset + 1], NumberStyles.None, CultureInfo.InvariantCulture, out port))
                return UsageError();
            sshOffset += 2;
        }
        bool sshNetwork = sshOffset < args.Length && args[sshOffset] == "--network";
        if (sshNetwork) sshOffset++;
        if (!TryArtifactDirectory(args.AsSpan(sshOffset), out string artifacts)) return UsageError();
        await HostSsh.RunAsync(artifacts, args[1], port, sshNetwork);
        return 0;
    }

    bool interactive = args is ["--interactive", ..];
    bool debian = args is ["--interactive", "--debian", ..];
    bool enableNetwork = false;
    string? imagePath = null;
    var mountOptions = new List<MountOption>();
    var forwards = new List<(int HostPort, int GuestPort)>();
    int offset = 0;
    if (interactive)
    {
        try
        {
            offset = debian ? 2 : 1;
            if (debian && offset < args.Length && args[offset] == "--image")
            {
                if (offset + 1 >= args.Length || args[offset + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("--image requires a Debian rootfs image path.");
                imagePath = args[offset + 1];
                offset += 2;
            }
            enableNetwork = offset < args.Length && args[offset] == "--network";
            if (enableNetwork) offset++;
            var ports = new HashSet<int>();
            while (offset < args.Length && args[offset] == "--forward")
            {
                if (offset + 1 >= args.Length || !TryForward(args[offset + 1], out var forward))
                {
                    throw new ArgumentException("--forward requires a host-port:guest-port pair.");
                }
                if (forward.HostPort != 0 && !ports.Add(forward.HostPort))
                {
                    throw new ArgumentException($"Duplicate host forward port: {forward.HostPort}");
                }
                forwards.Add(forward);
                offset += 2;
            }
            mountOptions = MountOption.Parse(args.AsSpan(offset), out int used);
            offset += used;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return UsageError();
        }
    }
    if (!TryArtifactDirectory(args.AsSpan(offset), out string artifactDirectory)) return UsageError();

    if (interactive && Console.IsInputRedirected)
    {
        Console.Error.WriteLine("Interactive mode requires a terminal for standard input.");
        return 2;
    }

    string? rootfsImage = null;
    if (debian)
    {
        HostBoot.CheckPrepared(artifactDirectory);
        rootfsImage = await DebianRootfs.ResolveAsync(artifactDirectory, imagePath, Report, CancellationToken.None);
    }
    return HostBoot.Run(artifactDirectory, interactive, mountOptions, Report,
        enableNetwork: enableNetwork, forwardOptions: forwards, rootfsImage: rootfsImage);
}
catch (FileNotFoundException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (Exception ex) when (ex is WasmtimeException or HttpRequestException or SocketException or IOException or InvalidDataException or
    OperationCanceledException or TimeoutException or InvalidOperationException or Win32Exception or
    UnauthorizedAccessException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static bool TryArtifactDirectory(ReadOnlySpan<string> paths, out string directory)
{
    directory = "";
    if (paths.Length > 1 || (paths.Length == 1 && paths[0].StartsWith("--", StringComparison.Ordinal)))
    {
        return false;
    }
    directory = Path.GetFullPath(paths.Length == 1 ? paths[0] : ".artifacts");
    return true;
}

static bool TryForward(ReadOnlySpan<char> value, out (int HostPort, int GuestPort) forward)
{
    forward = default;
    int separator = value.IndexOf(':');
    if (separator < 0 ||
        !ushort.TryParse(value[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out ushort hostPort) ||
        !ushort.TryParse(value[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out ushort guestPort) ||
        guestPort == 0)
    {
        return false;
    }
    forward = (hostPort, guestPort);
    return true;
}

static int UsageError()
{
    Console.Error.WriteLine(Usage);
    return 2;
}

static void Report(string message)
{
    Console.Error.WriteLine($"[host] {message}");
    Console.Error.Flush();
}
