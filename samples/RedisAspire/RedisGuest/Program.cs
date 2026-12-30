using System.Globalization;
using LeanSteady.Sdk;

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};
var cancellationToken = shutdown.Token;

try
{
    if (args is ["--prepare", var prepareDirectory])
    {
        string prepared = Path.GetFullPath(prepareDirectory);
        using var prepareLock = ArtifactFiles.OpenLock(prepared, write: true);
        await GuestAssets.PrepareAsync(prepared, cancellationToken);
        await PreparedRunner.InstallAsync(prepared, AppContext.BaseDirectory, cancellationToken);
        return;
    }

    string directory = Environment.GetEnvironmentVariable("REDIS_GUEST_ARTIFACTS")
        ?? throw new InvalidOperationException("REDIS_GUEST_ARTIFACTS must point to the prepared artifact directory.");
    if (!int.TryParse(Environment.GetEnvironmentVariable("REDIS_HOST_PORT"), NumberStyles.None,
        CultureInfo.InvariantCulture, out int port) || port is < 0 or > 65535)
        throw new InvalidOperationException("REDIS_HOST_PORT must be an Aspire-allocated port or 0 for a standalone guest.");

    string requestedRam = Environment.GetEnvironmentVariable("REDIS_GUEST_RAM_MIB") ?? "256";
    if (!int.TryParse(requestedRam, NumberStyles.None, CultureInfo.InvariantCulture, out int memoryMiB))
        throw new InvalidOperationException("REDIS_GUEST_RAM_MIB must be a whole number of MiB.");

    using var assetsLock = ArtifactFiles.OpenLock(directory, write: false);
    string rootfs = await GuestAssets.VerifyAsync(directory, cancellationToken);
    Console.WriteLine($"Loading official unkernel {GuestAssets.KernelRelease}, host PID {Environment.ProcessId}.");
    await using var kernel = await LeanSteadyKernel.CompileAsync(GuestAssets.KernelDirectory(directory),
        Console.WriteLine, cancellationToken);
    using var output = Console.OpenStandardOutput();
    using var error = Console.OpenStandardError();
    await using var linux = await kernel.BootRootfsArchiveAsync(rootfs, memoryMiB, console: output,
        startupTimeout: TimeSpan.FromMinutes(2), cancellationToken: cancellationToken);

    var forward = linux.ForwardTcp(RedisServer.Port, port);
    Console.WriteLine($"Forwarding 127.0.0.1:{forward.HostPort} to guest 127.0.0.1:{RedisServer.Port}.");
    int exit = await RedisServer.RunAsync(linux, authenticate: false, output, error, cancellationToken);
    if (exit != 0) throw new InvalidOperationException($"Guest Redis exited (code {exit}).");
}
catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
{
}
