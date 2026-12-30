using System.Globalization;
using LeanSteady.Sdk;

const string memoryReport = """
    set -eu
    echo PG_MEMORY_BEGIN
    grep -E '^(MemTotal|MemFree|MemAvailable|Shmem):' /proc/meminfo
    df -Pk /tmp /dev/shm
    du -sk /tmp/leansteady-postgres/data/pg_wal
    echo PG_MEMORY_END
    """;

if (args is ["--prepare", var path])
{
    await PostgresAssets.PrepareAsync(Path.GetFullPath(path), CancellationToken.None);
    return;
}

bool interactive = args is ["--interactive"];
if (!interactive && args.Length != 0) throw new ArgumentException("Use --prepare <path> or --interactive.");
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
var token = shutdown.Token;
string assets = GetEnvironment("POSTGRES_GUEST_ARTIFACTS");
string password = GetEnvironment("POSTGRES_GUEST_PASSWORD");
if (password.Length != 48 || !password.All(Uri.IsHexDigit))
    throw new ArgumentException("POSTGRES_GUEST_PASSWORD must contain 48 hexadecimal characters.");
if (!int.TryParse(GetEnvironment("POSTGRES_HOST_PORT"), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
    || port is < 0 or > 65535)
    throw new ArgumentException("POSTGRES_HOST_PORT must be an Aspire port or 0 for a standalone guest.");
if (!int.TryParse(Environment.GetEnvironmentVariable("POSTGRES_GUEST_RAM_MIB") ?? "384",
    NumberStyles.None, CultureInfo.InvariantCulture, out int memoryMiB))
    throw new ArgumentException("POSTGRES_GUEST_RAM_MIB must be a RAM budget in MiB.");
bool clone = (Environment.GetEnvironmentVariable("POSTGRES_GUEST_INIT") ?? "template") switch
{
    "template" => true,
    "fresh" => false,
    _ => throw new ArgumentException("POSTGRES_GUEST_INIT must be template or fresh.")
};

try
{
    using var gate = PostgresAssets.Lock(assets, false);
    PostgresCluster.Mark("verify-start");
    string rootfs = await PostgresAssets.VerifyAsync(assets, token);
    string? template = clone ? await PostgresAssets.VerifyTemplateAsync(assets, token) : null;
    PostgresCluster.Mark("verify-end");
    Console.WriteLine($"Loading official unkernel {PostgresAssets.KernelRelease}, host PID {Environment.ProcessId}.");
    PostgresCluster.Mark("wasmtime-start");
    await using var kernel = await LeanSteadyKernel.CompileAsync(PostgresAssets.Kernel(assets), Console.WriteLine, token);
    PostgresCluster.Mark("wasmtime-end");
    using var output = Console.OpenStandardOutput();
    using var error = Console.OpenStandardError();
    PostgresCluster.Mark("boot-start");
    await using var session = await kernel.BootRootfsArchiveAsync(rootfs, memoryMiB, console: output,
        startupTimeout: TimeSpan.FromMinutes(2), cancellationToken: token);
    PostgresCluster.Mark("boot-end");

    await PostgresCluster.ConfigureAsync(session, password, template, output, error, token);
    var forward = session.ForwardTcp(PostgresServer.Port, port);
    Console.WriteLine($"Forwarding 127.0.0.1:{forward.HostPort} to guest 127.0.0.1:{PostgresServer.Port}.");
    bool started = false;
    try
    {
        PostgresCluster.Mark("server-start");
        await ControlAsync("start", token);
        PostgresCluster.Mark("server-ready");
        started = true;
        Console.WriteLine("PostgreSQL server started.");
        if (interactive)
        {
            while (await Console.In.ReadLineAsync(token) is string command)
            {
                if (command == "stop") break;
                if (command == "restart")
                {
                    await ControlAsync("restart", token);
                    Console.WriteLine("PostgreSQL server restarted in the same Linux session.");
                }
                if (command == "memory")
                {
                    int result = await session.RunAsync("/bin/sh", ["-ec", memoryReport],
                        standardOutput: output, standardError: error, cancellationToken: token);
                    if (result != 0) throw new InvalidOperationException($"Guest memory sample failed with exit code {result}.");
                }
                if (command == "fsync")
                {
                    const string probe = "/usr/libexec/postgresql18/pg_test_fsync -s 1 -f /tmp/leansteady-postgres/fsync-probe";
                    int result = await session.RunAsync("/bin/su", ["-s", "/bin/sh", "-c", probe, "postgres"],
                        standardOutput: output, standardError: error, cancellationToken: token);
                    if (result != 0) throw new InvalidOperationException($"Guest pg_test_fsync failed with exit code {result}.");
                    Console.WriteLine("PostgreSQL fsync probe complete.");
                }
            }
        }
        else
        {
            while (!session.Completion.IsCompleted)
            {
                await Task.Delay(TimeSpan.FromSeconds(4), token);
                await ControlAsync("status", token, quiet: true);
            }
            await session.Completion;
        }
    }
    finally
    {
        if (started && !session.Completion.IsCompleted)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await ControlAsync("stop", stop.Token);
        }
    }

    Task ControlAsync(string action, CancellationToken cancel, bool quiet = false) =>
        PostgresServer.ControlAsync(session, action, quiet ? Stream.Null : output, error, cancel, includeServerLog: true);
}
catch (OperationCanceledException) when (token.IsCancellationRequested)
{
}

static string GetEnvironment(string name) =>
    Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Set {name} before starting PostgreSQL.");
