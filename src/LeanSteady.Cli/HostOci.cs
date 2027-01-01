using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using LeanSteady.Sdk;
using LeanSteady.Sdk.Oci;
using Wasmtime;

namespace LeanSteady.Cli;

internal static class HostOci
{
    private const string CacheVariable = "LEANSTEADY_OCI_CACHE";
    private const string RunUsage = """
        Usage: leansteady run [-p HOST:CONTAINER]... [-e KEY[=VALUE]]... IMAGE [COMMAND...]
        Run a public Docker Hub Linux ARM64 image. COMMAND replaces the image Cmd and keeps its Entrypoint.
        -p forwards TCP on 127.0.0.1. Use HOST=0 to select an available port.
        -e KEY takes the value from the host environment. Options precede IMAGE.
        """;

    public static async Task<int> RunAsync(string[] args, Action<string> report)
    {
        string usage = args[0] switch
        {
            "pull" => "Usage: leansteady pull IMAGE",
            "images" => "Usage: leansteady images",
            _ => RunUsage
        };
        if (args is [_, "--help"])
        {
            Console.WriteLine(usage);
            return 0;
        }

        RunOptions? options;
        try
        {
            options = args[0] switch
            {
                "run" => ParseRun(args),
                "pull" when args.Length == 2 && !args[1].StartsWith('-') => null,
                "images" when args.Length == 1 => null,
                "pull" => throw new ArgumentException("pull requires one image reference."),
                _ => throw new ArgumentException("images accepts no options or image references.")
            };
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            Console.Error.WriteLine(usage);
            return 2;
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler interrupt = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += interrupt;
        try
        {
            using var termination = OperatingSystem.IsWindows() ? null
                : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
                {
                    context.Cancel = true;
                    cancellation.Cancel();
                });
            var token = cancellation.Token;
            string cache = ResolveCache();
            using var store = new OciImageStore(cache);
            if (args[0] == "images")
            {
                var images = await store.ListAsync(token);
                Console.WriteLine($"{"REPOSITORY",-36} {"TAG",-18} {"IMAGE ID",-12} {"SIZE",14} DIGEST");
                foreach (var image in images)
                {
                    string size = image.Size.ToString(CultureInfo.InvariantCulture) + " B";
                    Console.WriteLine($"{image.Repository,-36} {image.Tag ?? "<none>",-18} {image.Id[7..19],-12} {size,14} {image.ManifestDigest}");
                }
                return 0;
            }

            if (options is null)
            {
                var pulled = await store.PullAsync(args[1], token);
                Console.WriteLine($"{pulled.Reference} {pulled.Manifest.Digest}");
                return 0;
            }

            var imageToRun = await store.GetAsync(options.Image, token);
            string kernelDirectory = await OciPreparedKernel.GetAsync(cache, report, token);
            await using var kernel = await LeanSteadyKernel.CompileAsync(kernelDirectory, report, token);
            using var output = Console.OpenStandardOutput();
            using var errorOutput = Console.OpenStandardError();
            return await LeanSteadyOciRunner.RunAsync(kernel, imageToRun, options.Command, options.Environment,
                options.Ports, standardOutput: output, standardError: errorOutput, report: report, cancellationToken: token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("LeanSteady canceled the image operation.");
            return 130;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or SocketException or
            WasmtimeException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or
            Win32Exception or TimeoutException or OperationCanceledException or NotSupportedException)
        {
            Console.Error.WriteLine($"LeanSteady {args[0]}: {error.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= interrupt;
        }
    }

    private static RunOptions ParseRun(string[] args)
    {
        var ports = new List<(int HostPort, int GuestPort)>();
        var hostPorts = new HashSet<int>();
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        int index = 1;
        while (index < args.Length && args[index].StartsWith('-'))
        {
            string option = args[index++];
            if (option == "--") break;
            switch (option)
            {
                case "-p":
                    if (index >= args.Length || !TryParsePort(args[index++], out var port))
                        throw new ArgumentException("-p requires HOST:CONTAINER TCP ports (HOST 0-65535, CONTAINER 1-65535).");
                    if (port.HostPort != 0 && !hostPorts.Add(port.HostPort))
                        throw new ArgumentException($"Duplicate host TCP port {port.HostPort}.");
                    ports.Add(port);
                    break;
                case "-e":
                    if (index >= args.Length)
                        throw new ArgumentException("-e requires KEY or KEY=VALUE.");
                    string assignment = args[index++];
                    int equals = assignment.IndexOf('=');
                    string key = equals < 0 ? assignment : assignment[..equals];
                    if (key.Length == 0 || key.Contains('\0') || equals < 0 && key.StartsWith('-'))
                        throw new ArgumentException("-e requires a nonempty environment variable name.");
                    environment[key] = equals < 0 ? System.Environment.GetEnvironmentVariable(key) : assignment[(equals + 1)..];
                    break;
                default:
                    throw new ArgumentException("Unsupported run option. Use -p or -e before IMAGE.");
            }
        }
        if (index == args.Length) throw new ArgumentException("run requires an image reference.");
        return new RunOptions(args[index], args[(index + 1)..], environment, ports);
    }

    private static bool TryParsePort(ReadOnlySpan<char> text, out (int HostPort, int GuestPort) port)
    {
        port = default;
        int colon = text.IndexOf(':');
        if (colon < 0 ||
            !ushort.TryParse(text[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out ushort host) ||
            !ushort.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out ushort guest) ||
            guest == 0)
            return false;
        port = (host, guest);
        return true;
    }

    private static string ResolveCache()
    {
        string? directory = Environment.GetEnvironmentVariable(CacheVariable);
        if (!string.IsNullOrEmpty(directory))
            return Path.IsPathFullyQualified(directory) ? Path.GetFullPath(directory)
                : throw new ArgumentException($"{CacheVariable} requires an absolute path.");

        string baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(baseDirectory))
            throw new InvalidOperationException($"Set {CacheVariable} to a writable absolute path.");
        return Path.Combine(baseDirectory, "LeanSteady", "Oci");
    }

    private sealed record RunOptions(string Image, string[] Command, Dictionary<string, string?> Environment,
        List<(int HostPort, int GuestPort)> Ports);
}
