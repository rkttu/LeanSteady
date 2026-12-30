using System.Globalization;
using System.Runtime.InteropServices;
using LeanSteady.Sdk;

using var shutdown = new CancellationTokenSource();
if (OperatingSystem.IsWindows()) Console.CancelKeyPress += Cancel;
using var terminate = OperatingSystem.IsWindows() ? null :
    PosixSignalRegistration.Create(PosixSignal.SIGTERM, CancelSignal);
using var interrupt = OperatingSystem.IsWindows() ? null :
    PosixSignalRegistration.Create(PosixSignal.SIGINT, CancelSignal);

try
{
    await using var appHost = await AppHostShutdown.AttachAsync(shutdown);
    CancellationToken token = shutdown.Token;
    try
    {
        token.ThrowIfCancellationRequested();
        string cache = GuestAssetCache.DirectoryPath();
        switch (args)
        {
            case ["redis" or "postgres"]:
                Console.WriteLine($"LeanSteady {args[0]} runner: {RuntimeInformation.RuntimeIdentifier}, PID {Environment.ProcessId}.");
                await ServeAsync(cache, redis: args[0] == "redis", token);
                break;
            case ["prepare", "redis" or "postgres" or "all"]:
                await PreparedGuestAssets.PrepareAsync(cache, args[1], token);
                break;
            default:
                throw new ArgumentException("Use redis, postgres, or prepare redis|postgres|all.");
        }
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested)
    {
        // ServeAsync has already disposed the TCP forward, Linux session, and Wasmtime instance.
        if (args is ["redis" or "postgres"])
            Console.WriteLine($"LeanSteady {args[0]} runner released its guest resources.");
        if (appHost is not null) await appHost.ConfirmShutdownAsync();
    }
    return 0;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"LeanSteady guest failed: {exception.GetBaseException().Message}");
    return 1;
}
finally
{
    if (OperatingSystem.IsWindows()) Console.CancelKeyPress -= Cancel;
}

void Cancel(object? sender, ConsoleCancelEventArgs eventArgs)
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
}

void CancelSignal(PosixSignalContext context)
{
    context.Cancel = true;
    shutdown.Cancel();
}

static async Task ServeAsync(string cache, bool redis, CancellationToken token)
{
    string prefix = redis ? "REDIS" : "POSTGRES";
    string passwordVariable = $"{prefix}_GUEST_PASSWORD";
    string password = Environment.GetEnvironmentVariable(passwordVariable) ?? "";
    Environment.SetEnvironmentVariable(passwordVariable, null);
    if (password.Length != 48 || password.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
        throw new ArgumentException($"{passwordVariable} must contain 48 lowercase hexadecimal characters.");

    int hostPort = ReadInteger($"{prefix}_HOST_PORT", "0", 0, ushort.MaxValue);
    int memoryMiB = ReadInteger($"{prefix}_GUEST_RAM_MIB", redis ? "256" : "384", 256, 2048);
    if (memoryMiB % 64 != 0) throw new ArgumentException($"{prefix}_GUEST_RAM_MIB must be a multiple of 64.");
    bool useTemplate = !redis && (Environment.GetEnvironmentVariable("POSTGRES_GUEST_INIT") ?? "template") switch
    {
        "template" => true,
        "fresh" => false,
        _ => throw new ArgumentException("POSTGRES_GUEST_INIT must be template or fresh.")
    };

    string service = redis ? "redis" : "postgres";
    await PreparedGuestAssets.PrepareAsync(cache, service, token);
    Console.WriteLine($"Loading official unkernel {PreparedGuestAssets.KernelRelease}, host PID {Environment.ProcessId}.");
    await using var kernel = await CompileKernelAsync(cache, token);
    using var output = Console.OpenStandardOutput();
    using var error = Console.OpenStandardError();
    await using var guest = await kernel.BootRootfsArchiveAsync(PreparedGuestAssets.RootfsPath(cache, service), memoryMiB, console: output,
        startupTimeout: TimeSpan.FromMinutes(2), cancellationToken: token);

    if (!redis)
    {
        await using var seed = useTemplate
            ? new FileStream(PreparedGuestAssets.PostgresTemplatePath(cache), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
            : null;
        await PostgresCluster.ConfigureFromArchiveAsync(guest, password, seed, output, error, token);
    }

    if (redis)
        await ServeRedisAsync(guest, password, hostPort, output, error, token);
    else
        await ServePostgresAsync(guest, hostPort, output, error, token);
}

static async Task<LeanSteadyKernel> CompileKernelAsync(string cache, CancellationToken token)
{
    using var lease = await GuestAssetCache.LockAsync(cache, "compile", token);
    return await LeanSteadyKernel.CompileAsync(PreparedGuestAssets.KernelDirectory(cache), Console.WriteLine, token);
}

static async Task ServeRedisAsync(LeanSteadySession guest, string password, int hostPort, Stream output, Stream error,
    CancellationToken token)
{
    await RedisServer.ConfigureAuthenticationAsync(guest, password, token);
    await using var forward = OpenForward(guest, RedisServer.Port, hostPort);
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    Task<int> server = RedisServer.RunAsync(guest, authenticate: true, output, error, stop.Token);
    try
    {
        Task finished = await Task.WhenAny(server, forward.Completion, guest.Completion).WaitAsync(token);
        await finished;
        if (finished == server)
            throw new InvalidOperationException($"Guest Redis exited (code {await server}).");
        throw new InvalidOperationException("Guest Redis session or TCP forward stopped.");
    }
    finally
    {
        stop.Cancel();
        await ((Task)server).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}

static async Task ServePostgresAsync(LeanSteadySession guest, int hostPort, Stream output, Stream error, CancellationToken token)
{
    bool started = false;
    try
    {
        await PostgresServer.ControlAsync(guest, "start", output, error, token);
        started = true;
        await using var forward = OpenForward(guest, PostgresServer.Port, hostPort);
        while (true)
        {
            Task poll = Task.Delay(TimeSpan.FromSeconds(4), token);
            Task finished = await Task.WhenAny(poll, forward.Completion, guest.Completion);
            await finished;
            if (finished != poll)
                throw new InvalidOperationException("Guest PostgreSQL session or TCP forward stopped.");
            await PostgresServer.ControlAsync(guest, "status", Stream.Null, error, token);
        }
    }
    finally
    {
        if (started && !guest.Completion.IsCompleted)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                await PostgresServer.ControlAsync(guest, "stop", output, error, stop.Token);
            }
            catch (Exception exception) when (token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"PostgreSQL stop failed before disposing the guest: {exception.Message}");
            }
        }
    }
}

static LeanSteadyTcpForward OpenForward(LeanSteadySession guest, int guestPort, int hostPort)
{
    var forward = guest.ForwardTcp(guestPort, hostPort);
    Console.WriteLine($"Forwarding 127.0.0.1:{forward.HostPort} to guest 127.0.0.1:{guestPort}.");
    return forward;
}

static int ReadInteger(string variable, string fallback, int min, int max)
{
    if (int.TryParse(Environment.GetEnvironmentVariable(variable) ?? fallback, NumberStyles.None,
        CultureInfo.InvariantCulture, out int value) && value >= min && value <= max)
        return value;
    throw new ArgumentException($"{variable} must be a whole number from {min} to {max}.");
}
