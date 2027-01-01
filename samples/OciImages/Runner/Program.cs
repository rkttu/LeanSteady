using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeanSteady.Sdk.Oci;
using LeanSteady.Samples.OciImages;

if (args.Length == 0 || args is ["--help"])
{
    Console.WriteLine("""
        LeanSteady Docker Official Images sample
        prepare [redis|nginx|postgres|all] [--work DIRECTORY] [--pins FILE] [--offline]
        verify [redis|nginx|postgres|all] [--work DIRECTORY] [--pins FILE] [--offline]
            [--kernel DIRECTORY] [--timeout SECONDS] [--redis-shutdown-command] [--postgres-scram]
        resolve --pins FILE [--work DIRECTORY]
        """);
    return args.Length == 0 ? 2 : 0;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

try
{
    var options = SampleOptions.Parse(args);
    var token = cancellation.Token;
    if (options.Action == "verify" && (!File.Exists(Path.Combine(options.Kernel, "boot", "initrd")) ||
        !File.Exists(Path.Combine(options.Kernel, "unkernel-asyncify.wasm"))))
        throw new ArgumentException("Prepare the official kernel with LeanSteady.Cli --prepare or supply --kernel.");

    Directory.CreateDirectory(options.Work);
    using var registry = new OciRegistryClient(Path.Combine(options.Work, "registry"));
    if (options.Action == "resolve")
    {
        var resolved = new Dictionary<string, OciImagePin>(StringComparer.Ordinal);
        foreach (string service in options.Services)
        {
            var pin = await registry.ResolveAsync(SampleOptions.Reference(service), token);
            await registry.PullAsync(pin, cancellationToken: token);
            resolved.Add(service, pin);
        }
        await OciImagePin.SaveAsync(options.Pins, resolved, token);
        Console.WriteLine($"Saved {resolved.Count} Linux ARM64 pins to {options.Pins}");
        return 0;
    }

    var web = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    var indented = new JsonSerializerOptions(web) { WriteIndented = true };
    var pins = await OciImagePin.LoadAsync(options.Pins, token);
    var evidence = new Dictionary<string, object>(StringComparer.Ordinal);
    bool passed = true;
    foreach (string service in options.Services)
    {
        if (!pins.TryGetValue(service, out var pin) || pin.Reference != SampleOptions.Reference(service))
            throw new InvalidDataException($"The pin file has no valid pin for {SampleOptions.Reference(service)}.");

        var timer = Stopwatch.StartNew();
        var image = await registry.PullAsync(pin, options.Offline, token);
        double registrySeconds = Math.Round(timer.Elapsed.TotalSeconds, 3);
        string archive = Path.Combine(options.Work, $"{service}-rootfs.tar");
        timer.Restart();
        await OciLayerMerger.MergeAsync(image.Layers, archive, token);
        var preparation = new
        {
            registrySeconds, indexDigest = image.Index.Digest, manifestDigest = image.Manifest.Digest,
            image.CacheHits, image.Downloads, image.DownloadBytes,
            mergeSeconds = Math.Round(timer.Elapsed.TotalSeconds, 3), archiveBytes = new FileInfo(archive).Length
        };
        ServiceResult? verification = null;
        if (options.Action == "verify")
        {
            verification = await ServiceVerifier.RunAsync(service, image.RuntimeConfig, archive, options.Kernel,
                options.TimeoutSeconds, Path.Combine(options.Work, $"{service}{options.AdjustmentSuffix}.log"),
                options.RedisShutdown, options.PostgresScram, token);
            passed &= verification.Passed;
        }
        var item = new { preparation, verification };
        evidence.Add(service, item);
        Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object> { [service] = item }, web));
    }

    string evidenceName = options.Action == "prepare" && options.Offline ? "prepare-offline" : options.Action + options.AdjustmentSuffix;
    await File.WriteAllTextAsync(Path.Combine(options.Work, evidenceName + ".json"),
        JsonSerializer.Serialize(evidence, indented) + "\n", token);
    return passed ? 0 : 1;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("OCI sample canceled.");
    return 130;
}
catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or HttpRequestException or JsonException or
    UnauthorizedAccessException or InvalidOperationException or TimeoutException or OperationCanceledException)
{
    Console.Error.WriteLine($"OCI sample failed: {error.Message}");
    return 1;
}

internal sealed record SampleOptions(string Action, IReadOnlyList<string> Services, string Work, string Kernel,
    string Pins, bool Offline, bool RedisShutdown, bool PostgresScram, int TimeoutSeconds)
{
    private static readonly string[] OfficialServices = ["redis", "nginx", "postgres"];
    internal string AdjustmentSuffix => RedisShutdown || PostgresScram ? "-adjusted" : "";
    internal static string Reference(string service) => $"docker.io/library/{service}:alpine";

    internal static SampleOptions Parse(string[] args)
    {
        string action = args[0];
        if (action is not ("prepare" or "verify" or "resolve"))
            throw new ArgumentException("Expected prepare, verify or resolve. Use --help for usage.");

        var services = new List<string>();
        string work = Path.Combine(".artifacts", "oci-sdk");
        string? kernel = null;
        string? pins = null;
        bool offline = false;
        bool redisShutdown = false;
        bool postgresScram = false;
        int timeout = 300;
        for (int index = 1; index < args.Length; index++)
        {
            string argument = args[index];
            switch (argument)
            {
                case "all":
                case "redis":
                case "nginx":
                case "postgres":
                    services.Add(argument);
                    break;
                case "--work":
                    work = ReadValue();
                    break;
                case "--pins":
                    pins = ReadValue();
                    break;
                case "--offline" when action != "resolve":
                    offline = true;
                    break;
                case "--kernel" when action == "verify":
                    kernel = ReadValue();
                    break;
                case "--redis-shutdown-command" when action == "verify":
                    redisShutdown = true;
                    break;
                case "--postgres-scram" when action == "verify":
                    postgresScram = true;
                    break;
                case "--timeout" when action == "verify":
                    if (!int.TryParse(ReadValue(), NumberStyles.None, CultureInfo.InvariantCulture, out timeout) ||
                        timeout is < 1 or > 86_400)
                        throw new ArgumentException("--timeout must be between 1 and 86400 seconds.");
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{argument}' for {action}. Use --help for usage.");
            }

            string ReadValue() => ++index < args.Length && args[index].Length > 0 && !args[index].StartsWith("--", StringComparison.Ordinal)
                ? args[index] : throw new ArgumentException($"Missing value for {argument}.");
        }

        string[] selected = services.Count == 0 || services.Contains("all") ? OfficialServices : [.. services.Distinct()];
        if (action == "resolve" && (pins is null || selected.Length != OfficialServices.Length))
            throw new ArgumentException("Resolving tags requires all three services and an explicit --pins output file.");
        work = Path.GetFullPath(work);
        return new SampleOptions(action, selected, work, Path.GetFullPath(kernel ?? Path.Combine(work, "kernel")),
            Path.GetFullPath(pins ?? Path.Combine(AppContext.BaseDirectory, "pins.json")), offline, redisShutdown, postgresScram, timeout);
    }
}
