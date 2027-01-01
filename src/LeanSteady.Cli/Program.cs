using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using LeanSteady.Cli;
using LeanSteady.Sdk;
using Wasmtime;

const string Usage = """
    Usage: leansteady [--interactive [--rootfs image-or-tar | --debian [--image image-or-tar]] [--network] [--forward host-port:guest-port]... [--mount host-directory [--at guest-directory] [--read-only]]...] [--jit] [artifact-directory]
           leansteady --prepare artifact-directory [bundle.zip]
           leansteady --mcp [--rootfs image-or-tar] [--jit] [artifact-directory]
           leansteady --ssh public-key-file [--port host-port] [--network] [--jit] [artifact-directory]
           leansteady --test [--jit] [artifact-directory]
           leansteady --verify [--skip-prepare] [--jit] [artifact-directory]
           leansteady pull IMAGE
           leansteady images
           leansteady run [-p HOST:CONTAINER]... [-e KEY[=VALUE]]... IMAGE [COMMAND...]

    Image commands use public Docker Hub Linux ARM64 images. Run leansteady run --help for details.
    """;

try
{
    if (args is ["--help"])
    {
        Console.WriteLine(Usage);
        return 0;
    }

    if (args is ["pull" or "images" or "run", ..])
        return await HostOci.RunAsync(args, Report);

    if (args is ["--prepare", ..])
    {
        if (args.Length is < 2 or > 3) return UsageError();
        await LeanSteadyBundle.BuildAsync(args[1], args.Length == 3 ? args[2] : null, Console.WriteLine);
        return 0;
    }

    if (args is ["--mcp", ..])
    {
        int mcpOffset = 1;
        string? mcpRootfs = null;
        if (args is ["--mcp", "--rootfs", ..])
        {
            if (args.Length < 3 || args[2].StartsWith("--", StringComparison.Ordinal)) return UsageError();
            mcpRootfs = Path.GetFullPath(args[2]);
            mcpOffset = 3;
        }
        if (!TryBootOptions(args.AsSpan(mcpOffset), out string artifacts, out var mcpMode)) return UsageError();
        await HostMcp.RunAsync(artifacts, mcpRootfs, Report, mcpMode);
        return 0;
    }

    if (args is ["--test" or "--verify", ..])
    {
        bool smokeOnly = args[0] == "--test";
        bool skipPrepare = !smokeOnly && args.Length > 1 && args[1] == "--skip-prepare";
        if (!TryBootOptions(args.AsSpan(skipPrepare ? 2 : 1), out string artifacts, out var testMode)) return UsageError();
        await HostVerification.RunAsync(artifacts, smokeOnly, prepare: !smokeOnly && !skipPrepare, testMode);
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
        if (!TryBootOptions(args.AsSpan(sshOffset), out string artifacts, out var sshMode)) return UsageError();
        await HostSsh.RunAsync(artifacts, args[1], port, sshNetwork, sshMode);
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
            if (offset < args.Length && args[offset] == (debian ? "--image" : "--rootfs"))
            {
                if (offset + 1 >= args.Length || args[offset + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"{args[offset]} requires a root filesystem image or tar archive path.");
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
    if (!TryBootOptions(args.AsSpan(offset), out string artifactDirectory, out var executionMode)) return UsageError();

    if (interactive && Console.IsInputRedirected)
    {
        Console.Error.WriteLine("Interactive mode requires a terminal for standard input.");
        return 2;
    }

    bool useRootfs = debian || imagePath is not null;
    if (useRootfs) HostBoot.CheckPrepared(artifactDirectory);
    using var rootfs = useRootfs
        ? await RootfsImage.ResolveAsync(artifactDirectory, imagePath, Report, CancellationToken.None) : null;
    return HostBoot.Run(artifactDirectory, interactive, mountOptions, Report,
        enableNetwork: enableNetwork, forwardOptions: forwards, rootfs: rootfs, executionMode: executionMode);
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

static bool TryBootOptions(ReadOnlySpan<string> paths, out string directory, out KwemuExecutionMode executionMode)
{
    executionMode = KwemuExecutionMode.Interpreter;
    if (paths is ["--jit", ..])
    {
        executionMode = KwemuExecutionMode.Jit;
        paths = paths[1..];
    }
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
