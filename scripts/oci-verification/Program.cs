using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using LeanSteady.Samples.OciImages;

bool privateConsole = args.FirstOrDefault() == ConsoleSignals.PrivateConsole;
if (privateConsole)
    args = args[1..];
if (args.Length != 3 || !File.Exists(args[0]) || !File.Exists(args[1]))
{
    Console.Error.WriteLine("Usage: OciVerification LEANSTEADY_EXECUTABLE POSTGRES_PROBE_EXECUTABLE NEW_OUTPUT_DIRECTORY");
    return 2;
}
args = args.Select(Path.GetFullPath).ToArray();
if (Directory.Exists(args[2]) && Directory.EnumerateFileSystemEntries(args[2]).Any())
{
    Console.Error.WriteLine("Choose an empty output directory to keep this run isolated from previous runs.");
    return 2;
}
if (OperatingSystem.IsWindows() && !privateConsole)
{
    int result = ConsoleSignals.StartInPrivateConsole(args);
    string report = Path.Combine(args[2], "verification.json");
    if (File.Exists(report))
        Console.WriteLine(await File.ReadAllTextAsync(report));
    return result;
}
if (OperatingSystem.IsWindows())
{
    if (!ConsoleSignals.IsPrivateConsole())
    {
        Console.Error.WriteLine("The verification worker requires its own Windows console.");
        return 2;
    }
    ConsoleSignals.EnableControlC();
    Console.CancelKeyPress += (_, args) => args.Cancel = true;
}

return await new Verification(args[0], args[1], args[2]).RunAsync();

internal sealed class Verification(string cli, string pgProbe, string output)
{
    private const string Redis = "redis:alpine";
    private const string Nginx = "library/nginx:alpine";
    private const string Postgres = "docker.io/library/postgres:alpine";
    private const string Alpine = "alpine:3.23";
    private const string NginxDigest = "nginx@sha256:a8fb18930226142341addf4d27fec1a9960d21391d1240e3ece1a2b694624ec8";
    private const string NginxUnprivileged = "nginxinc/nginx-unprivileged:stable-alpine";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string cache = Path.Combine(output, "cache");
    private readonly string emptyPath = Path.Combine(output, "empty-path");
    private readonly string password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
    private readonly List<Check> checks = [];

    internal async Task<int> RunAsync()
    {
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(emptyPath);
        await CheckAsync("empty-inventory", async () => (await CommandAsync("empty-inventory", ["images"], offline: true)).Evidence);
        await CheckAsync("unsupported-option", async () =>
        {
            var observed = await CommandAsync("unsupported-option", ["run", "--detach", Alpine], offline: true, expected: 2);
            Require(observed.Error.Contains("Unsupported run option", StringComparison.OrdinalIgnoreCase),
                "The diagnostic did not identify an unsupported run option.");
            return observed.Evidence;
        });
        await CheckAsync("bad-reference", async () =>
        {
            var observed = await CommandAsync("bad-reference", ["pull", "example.invalid/test:arm64"], offline: true, expected: 1);
            return observed.Evidence;
        });
        await CheckAsync("invalid-port", async () =>
        {
            var observed = await CommandAsync("invalid-port", ["run", "-p", "0.0.0.0:8080:80", Alpine], offline: true, expected: 2);
            Require(observed.Error.Contains("HOST:CONTAINER", StringComparison.Ordinal), "The port error omitted the supported format.");
            return observed.Evidence;
        });
        await CheckAsync("pull-redis", async () => (await CommandAsync("pull-redis", ["pull", Redis])).Evidence);
        await CheckAsync("pull-nginx", async () => (await CommandAsync("pull-nginx", ["pull", Nginx])).Evidence);
        await CheckAsync("pull-postgres", async () => (await CommandAsync("pull-postgres", ["pull", Postgres])).Evidence);
        await CheckAsync("pull-digest", async () => (await CommandAsync("pull-digest", ["pull", NginxDigest])).Evidence);
        await CheckAsync("pull-default-tag", async () => (await CommandAsync("pull-default-tag", ["pull", "busybox"])).Evidence);
        await CheckAsync("run-cache-miss", async () =>
        {
            var observed = await CommandAsync("run-cache-miss", ["run", Alpine, "/bin/uname", "-m"]);
            Require(observed.Output.Trim() == "aarch64", "The guest did not report AArch64.");
            return observed.Evidence;
        });
        await CheckAsync("offline-inventory", async () =>
        {
            var observed = await CommandAsync("offline-inventory", ["images"], offline: true);
            string[] rows = observed.Output.Split('\n');
            foreach (var (image, tag) in new[] { ("redis", "alpine"), ("nginx", "alpine"), ("postgres", "alpine"),
                ("alpine", "3.23"), ("busybox", "latest") })
            {
                Require(rows.Any(row => Regex.IsMatch(row, $@"^docker.io/library/{image}\s+{Regex.Escape(tag)}\s+[a-f0-9]{{12}}\s+[1-9]\d* B\s")),
                    $"The offline inventory lacked a tag, ID, or size for {image}:{tag}.");
            }
            Require(rows.Any(row => row.Contains("<none>", StringComparison.Ordinal) && row.Contains(NginxDigest.Split('@')[1], StringComparison.Ordinal)),
                "The offline inventory did not include the explicit digest.");
            Require(observed.Output.Contains("SIZE", StringComparison.OrdinalIgnoreCase) &&
                observed.Output.Contains("IMAGE ID", StringComparison.OrdinalIgnoreCase),
                "The inventory did not identify image IDs and sizes.");
            return new { observed.Evidence, inventory = observed.Output.Trim() };
        });
        await CheckAsync("offline-miss", async () =>
        {
            var observed = await CommandAsync("offline-miss", ["run", "alpine:3.22", "/bin/true"], offline: true, expected: 1);
            Require(observed.Error.Length > 0, "The unavailable image had no error diagnostic.");
            return observed.Evidence;
        });
        await CheckAsync("guest-command-env-streams-exit", async () =>
        {
            var environment = new Dictionary<string, string> { ["LEANSTEADY_CHECK_INHERIT"] = "inherited" };
            var observed = await CommandAsync("guest-command-env-streams-exit", [
                "run", "-e", "LEANSTEADY_CHECK_INHERIT", "-e", "LEANSTEADY_CHECK_LITERAL=two words",
                Alpine, "/bin/sh", "-c", """
                printf '%s\n' "$LEANSTEADY_CHECK_INHERIT|$LEANSTEADY_CHECK_LITERAL|$PATH"
                printf '%s\n' guest-stderr >&2
                exit 17
                """
            ], offline: true, expected: 17, environment: environment);
            Require(observed.Output.Trim().StartsWith("inherited|two words|/", StringComparison.Ordinal),
                "The guest did not receive the inherited, explicit, and image environment variables.");
            Require(observed.Error.Contains("guest-stderr", StringComparison.Ordinal) &&
                !observed.Output.Contains("guest-stderr", StringComparison.Ordinal), "Guest stderr was not separate from stdout.");
            return observed.Evidence;
        });
        await CheckAsync("guest-minimal-rootfs", async () =>
        {
            var observed = await CommandAsync("guest-minimal-rootfs", ["run", "busybox", "uname", "-m"], offline: true);
            Require(observed.Output.Trim() == "aarch64", "The minimal rootfs did not execute the BusyBox command.");
            return observed.Evidence;
        });
        await CheckAsync("guest-working-directory", async () =>
        {
            var observed = await CommandAsync("guest-working-directory",
                ["run", Redis, "/bin/sh", "-c", "pwd"], offline: true);
            Require(observed.Output.Trim().EndsWith("/data", StringComparison.Ordinal),
                "The Redis image working directory was not applied.");
            return observed.Evidence;
        });
        await CheckAsync("guest-user", async () =>
        {
            var observed = await CommandAsync("guest-user",
                ["run", NginxUnprivileged, "/bin/sh", "-c", "id -u"], offline: false);
            Require(observed.Output.Trim().EndsWith("101", StringComparison.Ordinal),
                "The unprivileged image did not execute as UID 101.");
            return observed.Evidence;
        });
        await CheckAsync("port-in-use", async () =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var observed = await CommandAsync("port-in-use",
                    ["run", "-p", $"{port}:80", Nginx], offline: true, expected: 1);
                Require(observed.Error.Contains(port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),
                    "The port conflict diagnostic did not identify the host port.");
                return new { observed.Evidence, port };
            }
            finally
            {
                listener.Stop();
            }
        });
        await CheckAsync("redis", () => ServiceAsync("redis", Redis, 6379,
            (port, full, token) => ServiceProbes.RedisAsync(port, full, token), RedisShutdownAsync));
        await CheckAsync("nginx", () => ServiceAsync("nginx", NginxDigest, 80,
            (port, full, token) => ServiceProbes.NginxAsync(port, full, token), stop: null));
        await CheckAsync("postgres", () => ServiceAsync("postgres", Postgres, 5432, PostgresAsync, stop: null,
            arguments: ["-e", "POSTGRES_PASSWORD", "-e", "POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256"],
            environment: new Dictionary<string, string> { ["POSTGRES_PASSWORD"] = password }));
        await CheckAsync("cache-corruption-and-repair", CacheRepairAsync);

        var report = new
        {
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.OSArchitecture.ToString(),
            cli,
            preparedKernelSource = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LEANSTEADY_KERNEL_ASSET_DIRECTORY"))
                ? "pinned public release" : "local asset directory",
            cliPathContainsExternalTools = Directory.EnumerateFileSystemEntries(emptyPath).Any(),
            cancellation = OperatingSystem.IsWindows() ? "Ctrl+C in an isolated console" : "SIGINT",
            passed = checks.All(check => check.Failure is null),
            checks
        };
        string json = JsonSerializer.Serialize(report, Json);
        await File.WriteAllTextAsync(Path.Combine(output, "verification.json"), json);
        if (!OperatingSystem.IsWindows())
            Console.WriteLine(json);
        return report.passed ? 0 : 1;
    }

    private async Task CheckAsync(string name, Func<Task<object>> verify)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            object evidence = await verify();
            checks.Add(new Check(name, Seconds(timer), evidence, null));
        }
        catch (Exception error)
        {
            checks.Add(new Check(name, Seconds(timer), null, Redact(error.Message)));
        }
        await File.WriteAllTextAsync(Path.Combine(output, "progress.json"), JsonSerializer.Serialize(checks, Json));
    }

    private async Task<CommandResult> CommandAsync(string name, string[] arguments, bool offline = false, int expected = 0,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        using var process = Start(arguments, offline, environment);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(6));
        }
        finally
        {
            SampleProcess.Kill(process);
            await process.WaitForExitAsync();
        }
        CommandResult result = await SaveResultAsync(name, process.ExitCode, await stdout, await stderr);
        Require(process.ExitCode == expected, $"Expected exit {expected}, observed {process.ExitCode}. See {name}.stderr.log.");
        return result;
    }

    private async Task<object> ServiceAsync(string name, string image, int guestPort,
        Func<int, bool, CancellationToken, Task<JsonElement>> probe, Func<int, Task>? stop,
        string[]? arguments = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        int hostPort = ReservePort();
        var watch = Stopwatch.StartNew();
        using var process = Start(["run", "-p", $"{hostPort}:{guestPort}", .. arguments ?? [], image],
            offline: true, environment);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        bool forcedExit = false;
        bool stopRequested = false;
        try
        {
            await ReadyAsync();
            double readySeconds = Seconds(watch);
            IPAddress[] boundAddresses = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(listener => listener.Port == hostPort).Select(listener => listener.Address).ToArray();
            Require(boundAddresses.Length != 0 && boundAddresses.All(IPAddress.IsLoopback),
                "The forward did not exclusively bind to loopback.");

            using var checkTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            JsonElement check = await probe(hostPort, true, checkTimeout.Token);
            if (name == "postgres")
            {
                Require(check.GetProperty("authenticatedSql").GetBoolean() &&
                    check.GetProperty("badPasswordSqlState").GetString() == "28P01" &&
                    check.GetProperty("loopbackHbaMethod").GetString() == "scram-sha-256" &&
                    check.GetProperty("commit").GetBoolean() && check.GetProperty("rollback").GetBoolean(),
                    "PostgreSQL did not prove SCRAM authentication and transaction handling.");
            }
            var stopWatch = Stopwatch.StartNew();
            stopRequested = true;
            if (stop is null)
                ConsoleSignals.SendInterrupt(process);
            else
                await stop(hostPort);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(55));
            int expected = stop is null ? 130 : 0;
            Require(process.ExitCode == expected, $"Expected stop exit {expected}, observed {process.ExitCode}.");
            bool portClosed = await PortClosedAsync(hostPort);
            Require(portClosed, "The host loopback port remained open after process exit.");
            return new { image, hostPort, guestPort, readySeconds, shutdownSeconds = Seconds(stopWatch), check, process.ExitCode, portClosed };
        }
        finally
        {
            try
            {
                if (!process.HasExited && !stopRequested)
                {
                    ConsoleSignals.SendInterrupt(process);
                    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(55)); }
                    catch (TimeoutException) { forcedExit = true; }
                }
            }
            finally
            {
                if (!process.HasExited)
                {
                    forcedExit = true;
                    SampleProcess.Kill(process);
                }
                await process.WaitForExitAsync();
                await SaveResultAsync(name, process.ExitCode, await stdout, await stderr);
            }
            if (forcedExit)
                throw new ProbeException("The guest did not stop by the deadline and the verifier killed its process tree.");
        }

        async Task ReadyAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            string lastFailure = "No service response.";
            while (!timeout.IsCancellationRequested && !process.HasExited)
            {
                try
                {
                    await probe(hostPort, false, timeout.Token);
                    return;
                }
                catch (Exception error) when (error is IOException or SocketException or HttpRequestException or OperationCanceledException)
                {
                    lastFailure = error.Message;
                }
                try { await Task.Delay(400, timeout.Token); }
                catch (OperationCanceledException) { break; }
            }
            throw new ProbeException($"Service did not reach readiness. {lastFailure}");
        }
    }

    private async Task<object> CacheRepairAsync()
    {
        string digest = NginxDigest.Split('@')[1].Split(':')[1];
        string blobDirectory = Path.Combine(cache, "sha256");
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(blobDirectory, digest)));
        string layer = manifest.RootElement.GetProperty("layers").EnumerateArray().Last().GetProperty("digest").GetString()
            ?? throw new ProbeException("The cached manifest did not contain a layer digest.");
        Require(layer.StartsWith("sha256:", StringComparison.Ordinal) && layer.Length == 71 &&
            layer.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0, "Invalid cached layer digest.");
        string blob = Path.Combine(blobDirectory, layer[7..]);
        using (var stream = new FileStream(blob, FileMode.Open, FileAccess.ReadWrite))
        {
            int first = stream.ReadByte();
            Require(first != -1, "The cached layer was empty before corruption.");
            stream.Position = 0;
            stream.WriteByte((byte)(first ^ 0xff));
        }

        var rejected = await CommandAsync("cache-corruption", ["run", NginxDigest, "/bin/true"], offline: true, expected: 1);
        Require(rejected.Error.Length > 0, "The damaged cache returned no error diagnostic.");
        await CommandAsync("cache-repair", ["pull", NginxDigest]);
        using (var stream = File.OpenRead(blob))
            Require(Convert.ToHexStringLower(await SHA256.HashDataAsync(stream)) == layer[7..],
                "The repaired layer did not match its digest.");
        Require(!Directory.EnumerateFiles(cache, "*.part*", SearchOption.AllDirectories).Any(),
            "Temporary download files remained after cache repair.");
        return new { layer, offlineRejected = true, hashRestored = true };
    }

    private Task<JsonElement> PostgresAsync(int port, bool full, CancellationToken token) =>
        ServiceProbes.PostgresAsync(port, password, full, token, (mode, port) =>
        {
            var start = new ProcessStartInfo(pgProbe, [mode, port.ToString(CultureInfo.InvariantCulture), "postgres", "postgres"])
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            return start;
        });

    private static async Task RedisShutdownAsync(int port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync("*3\r\n$8\r\nSHUTDOWN\r\n$6\r\nNOSAVE\r\n$3\r\nNOW\r\n"u8.ToArray(), timeout.Token);
        try
        {
            Require(await stream.ReadAsync(new byte[1], timeout.Token) == 0,
                "Redis returned a reply to SHUTDOWN instead of closing its connection.");
        }
        catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            // Disposing a forward may reset its host socket as the guest exits.
        }
    }

    private Process Start(string[] arguments, bool offline, IReadOnlyDictionary<string, string>? environment)
    {
        var start = new ProcessStartInfo(cli, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["LEANSTEADY_OCI_CACHE"] = cache;
        start.Environment["PATH"] = emptyPath;
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        if (offline)
        {
            foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
                start.Environment[name] = "http://127.0.0.1:1";
            start.Environment["NO_PROXY"] = "";
            start.Environment["no_proxy"] = "";
        }
        if (environment is not null)
            foreach ((string name, string value) in environment)
                start.Environment[name] = value;
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the LeanSteady executable.");
    }

    private async Task<CommandResult> SaveResultAsync(string name, int exit, string stdout, string stderr)
    {
        string safeOutput = Redact(stdout);
        string safeError = Redact(stderr);
        await File.WriteAllTextAsync(Path.Combine(output, $"{name}.stdout.log"), safeOutput);
        await File.WriteAllTextAsync(Path.Combine(output, $"{name}.stderr.log"), safeError);
        Require(stdout == safeOutput && stderr == safeError, "The CLI or guest output exposed the PostgreSQL probe password.");
        return new CommandResult(exit, safeOutput, safeError);
    }

    private static int ReservePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private static async Task<bool> PortClosedAsync(int port)
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return false;
        }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endPoint => endPoint.Port == port);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProbeException(message);
    }

    private string Redact(string text) => ServiceProbes.Redact(text, password);
    private static double Seconds(Stopwatch stopwatch) => Math.Round(stopwatch.Elapsed.TotalSeconds, 3);

    private sealed record Check(string Name, double Seconds, object? Evidence, string? Failure);
    private sealed record CommandResult(int Exit, string Output, string Error)
    {
        internal object Evidence => new { exit = Exit };
    }
}
