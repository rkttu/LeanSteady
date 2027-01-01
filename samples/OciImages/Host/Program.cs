using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LeanSteady.Sdk;

const string provenance = """
    set -eu
    path=$(command -v "$1")
    real=$(readlink -f "$path")
    printf 'binary=%s\nresolved=%s\n' "$path" "$real"
    printf 'machine='; uname -m
    printf 'directory='; pwd
    printf 'launcher-uid='; id -u
    printf 'launcher-gid='; id -g
    sha256sum "$real"
    shift
    "$@"
    """;

const string supervisor = """
    set -eu
    signal=$1
    user=$2
    secret=$3
    shift 3
    if [ "$secret" = yes ]; then
        IFS= read -r POSTGRES_PASSWORD
        export POSTGRES_PASSWORD
    fi
    if [ -n "$user" ]; then
        if command -v gosu >/dev/null; then
            set -- gosu "$user" "$@"
        elif command -v su-exec >/dev/null; then
            set -- su-exec "$user" "$@"
        else
            printf '%s\n' 'Image User requires an in-image gosu or su-exec.' >&2
            exit 125
        fi
    fi
    exec 3<&0
    "$@" </dev/null 3<&- &
    service_pid=$!
    (
        if IFS= read -r control <&3; then
            [ "$control" = stop ] || exit 2
        fi
        kill -s "$signal" "$service_pid" 2>/dev/null || :
    ) &
    controller_pid=$!
    trap 'kill "$controller_pid" 2>/dev/null || :' EXIT
    wait "$service_pid"
    """;

try
{
    if (args.Length != 0) throw new ArgumentException("The host takes one JSON request on stdin.");
    string input = Console.ReadLine() ?? throw new InvalidDataException("Missing host request.");
    var request = JsonSerializer.Deserialize<Request>(input, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidDataException("Missing host request.");
    var (binary, version, port) = request.Service switch
    {
        "redis" => ("redis-server", "--version", 6379),
        "nginx" => ("nginx", "-v", 80),
        "postgres" => ("postgres", "--version", 5432),
        _ => throw new InvalidDataException("Unsupported service.")
    };
    if (request.Arguments.Length == 0 || string.IsNullOrEmpty(request.Arguments[0]))
        throw new InvalidDataException("The image must specify an executable.");
    if (request.Environment.Any(item => item.IndexOf('=') < 1 || item.StartsWith('-')))
        throw new InvalidDataException("Invalid image environment entry.");
    if (!request.WorkingDirectory.StartsWith('/') || request.WorkingDirectory.Contains('\0'))
        throw new InvalidDataException("Expected an absolute Linux working directory.");
    if (!request.StopSignal.All(char.IsAsciiLetterOrDigit) || request.StopSignal.Length == 0)
        throw new InvalidDataException("Invalid Linux stop signal.");
    if (request.User.StartsWith('-')) throw new InvalidDataException("Invalid image user.");
    if (request.Service == "postgres" && (request.Password is not { Length: 48 } || !request.Password.All(Uri.IsHexDigit)))
        throw new InvalidDataException("PostgreSQL requires a generated 48-character hex password.");
    if (request.Service != "postgres" && request.Password is not null)
        throw new InvalidDataException("Unexpected password for this service.");
    if (request.RedisShutdownCommand && request.Service != "redis")
        throw new InvalidDataException("The Redis shutdown command requires the Redis image.");

    var elapsed = Stopwatch.StartNew();
    using var process = Process.GetCurrentProcess();
    using var shutdown = new CancellationTokenSource();
    var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.TrySetResult(); };
    _ = Task.Run(() => { Console.ReadLine(); stop.TrySetResult(); });
    using var stopBoot = new CancellationTokenSource();
    _ = stop.Task.ContinueWith(_ =>
    {
        try { stopBoot.Cancel(); }
        catch (ObjectDisposedException) { }
    }, TaskScheduler.Default);

    Emit("compile-start");
    await using var kernel = await LeanSteadyKernel.CompileAsync(request.KernelDirectory, Console.Error.WriteLine, stopBoot.Token);
    Emit("compile-end");
    using var diagnostic = Console.OpenStandardError();
    await using (var linux = await kernel.BootRootfsArchiveAsync(request.Archive, request.MemoryMiB,
        console: diagnostic, startupTimeout: TimeSpan.FromSeconds(request.TimeoutSeconds), cancellationToken: stopBoot.Token))
    {
        Emit("boot-end");
        string[] environment = ["-i", .. request.Environment];
        using var versionOutput = new MemoryStream();
        int versionExit = await linux.RunAsync("/bin/busybox",
            ["env", .. environment, "/bin/sh", "-c", provenance, "provenance", binary, binary, version],
            standardOutput: versionOutput, standardError: versionOutput, workingDirectory: request.WorkingDirectory,
            cancellationToken: stopBoot.Token);
        Emit("provenance", new { exit = versionExit, text = Encoding.UTF8.GetString(versionOutput.ToArray()) });
        if (versionExit != 0) throw new InvalidOperationException("The image binary provenance command failed.");

        await using var forward = linux.ForwardTcp(port);
        var sendSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var serviceInput = new ServiceInput(request.Password, sendSignal.Task);
        string signal = request.StopSignal.StartsWith("SIG", StringComparison.Ordinal) ? request.StopSignal[3..] : request.StopSignal;
        Task<int> service = linux.RunAsync("/bin/busybox",
            ["env", .. environment, "/bin/sh", "-c", supervisor, "supervisor", signal, request.User,
                request.Password is null ? "no" : "yes", .. request.Arguments],
            standardInput: serviceInput, standardOutput: diagnostic, standardError: diagnostic,
            workingDirectory: request.WorkingDirectory, cancellationToken: shutdown.Token);
        Emit("forward", new { port = forward.HostPort, guestPort = forward.GuestPort });
        if (await Task.WhenAny(service, stop.Task) == stop.Task)
        {
            Emit("stop-requested", new { method = request.RedisShutdownCommand ? "redis-command" : "image-signal" });
            shutdown.CancelAfter(TimeSpan.FromSeconds(25));
            if (request.RedisShutdownCommand)
            {
                try
                {
                    await StopRedisAsync(forward.HostPort, shutdown.Token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                    Emit("redis-stop-failed", new { error = ex.Message });
                    sendSignal.TrySetResult();
                }
            }
            else sendSignal.TrySetResult();
        }
        int exit = await service;
        Emit("guest-exit", new { exit, requested = stop.Task.IsCompleted });
        if (exit != 0 || !stop.Task.IsCompleted) Environment.ExitCode = 1;
    }
    Emit("session-disposed");

    void Emit(string name, object? detail = null)
    {
        process.Refresh();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            name,
            elapsedMs = elapsed.ElapsedMilliseconds,
            workingSetBytes = process.WorkingSet64,
            peakWorkingSetBytes = process.PeakWorkingSet64,
            privateBytes = process.PrivateMemorySize64,
            detail
        }));
    }
}
catch (Exception error)
{
    Console.Error.WriteLine($"OCI host failed: {error.GetType().Name}: {error.Message}");
    Environment.ExitCode = 1;
}

static async Task StopRedisAsync(int port, CancellationToken cancellationToken)
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(8));
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
    var connection = client.GetStream();
    await connection.WriteAsync("*3\r\n$8\r\nSHUTDOWN\r\n$6\r\nNOSAVE\r\n$3\r\nNOW\r\n"u8.ToArray(), timeout.Token);
    if (await connection.ReadAsync(new byte[1], timeout.Token) != 0)
        throw new IOException("Redis sent a reply instead of closing the shutdown connection.");
}

internal sealed record Request(string Service, string Archive, string KernelDirectory, int MemoryMiB, int TimeoutSeconds,
    string[] Arguments, string[] Environment, string WorkingDirectory, string User, string StopSignal, string? Password,
    bool RedisShutdownCommand);

internal sealed class ServiceInput(string? password, Task stop) : Stream
{
    private ReadOnlyMemory<byte> _pending = password is null ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(password + "\n");
    private bool _stopped;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_pending.IsEmpty && !_stopped)
        {
            await stop.WaitAsync(cancellationToken);
            _pending = "stop\n"u8.ToArray();
            _stopped = true;
        }
        int count = Math.Min(buffer.Length, _pending.Length);
        _pending[..count].CopyTo(buffer);
        _pending = _pending[count..];
        return count;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
}
