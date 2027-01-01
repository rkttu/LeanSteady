using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using LeanSteady.Sdk.Oci;

namespace LeanSteady.Samples.OciImages;

internal static class ServiceVerifier
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    internal static async Task<ServiceResult> RunAsync(string service, OciRuntimeConfig config, string archive,
        string kernel, int timeoutSeconds, string logPath, bool redisShutdown, bool postgresScram,
        CancellationToken cancellationToken)
    {
        string? password = service == "postgres" ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)) : null;
        var request = SampleRequest.Create(service, config, archive, kernel, timeoutSeconds, password, redisShutdown, postgresScram);
        string[] injectedNames = service != "postgres" ? [] : postgresScram
            ? ["POSTGRES_PASSWORD", "POSTGRES_INITDB_ARGS"] : ["POSTGRES_PASSWORD"];
        var result = new ServiceResult(new
        {
            request.Service, request.MemoryMiB, request.TimeoutSeconds, request.Arguments, request.Environment,
            request.WorkingDirectory, request.User, request.StopSignal, request.RedisShutdownCommand,
            injectedEnvironmentNames = injectedNames
        });

        var start = Stopwatch.StartNew();
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        await using var guestLog = File.CreateText(logPath);
        using var process = Process.Start(SampleProcess.StartInfo("Host"))
            ?? throw new InvalidOperationException("Could not start the OCI guest host.");
        var forward = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? provenance = null;
        Task events = ReadEventsAsync();
        Task log = ReadLogAsync();
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, Web).AsMemory(), startup.Token);
            await process.StandardInput.FlushAsync(startup.Token);
            int port = await forward.Task.WaitAsync(startup.Token);
            result.HostPort = port;

            string lastError = "No protocol reply.";
            while (!startup.IsCancellationRequested && !process.HasExited)
            {
                try
                {
                    result.Readiness = await ProbeAsync(full: false, startup.Token);
                    result.ReadySeconds = Seconds(start);
                    break;
                }
                catch (Exception error) when (!startup.IsCancellationRequested && IsVerificationError(error))
                {
                    lastError = ServiceProbes.Redact(error.Message, password);
                    await Task.Delay(350, startup.Token);
                }
            }
            if (result.Readiness is null)
                throw new ProbeException($"Service did not reach protocol readiness. {lastError}");

            result.Check = await ProbeAsync(full: true, cancellationToken);
            result.Binary = await ServiceProbes.CheckBinaryAsync(archive,
                provenance ?? throw new ProbeException("Missing guest binary provenance."), cancellationToken);
            if (service == "postgres" && !result.Check.Value.GetProperty("authenticatedSql").GetBoolean())
                result.Failure = "PostgreSQL accepted an incorrect password on guest loopback.";
            else if (service == "postgres" && postgresScram &&
                result.Check.Value.GetProperty("loopbackHbaMethod").GetString() != "scram-sha-256")
                result.Failure = "PostgreSQL did not apply SCRAM authentication to guest IPv4 loopback.";

            Task<JsonElement> ProbeAsync(bool full, CancellationToken token) => service switch
            {
                "redis" => ServiceProbes.RedisAsync(port, full, token),
                "nginx" => ServiceProbes.NginxAsync(port, full, token),
                "postgres" => ServiceProbes.PostgresAsync(port, password!, full, token),
                _ => throw new InvalidOperationException("Unknown service.")
            };
        }
        catch (Exception error) when (IsVerificationError(error))
        {
            result.Failure = error is OperationCanceledException && startup.IsCancellationRequested &&
                !cancellationToken.IsCancellationRequested ? "The host or service exceeded the startup deadline." :
                ServiceProbes.Redact(error.Message, password);
        }
        finally
        {
            var stopping = Stopwatch.StartNew();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            try
            {
                if (!process.HasExited)
                {
                    await process.StandardInput.WriteLineAsync("stop".AsMemory(), deadline.Token);
                    await process.StandardInput.FlushAsync(deadline.Token);
                }
            }
            catch (IOException)
            {
                // The host may already have closed its request pipe.
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                result.ForcedHostKill = true;
                SampleProcess.Kill(process);
            }

            try { process.StandardInput.Close(); }
            catch (IOException) { }
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                result.ForcedHostKill = true;
                SampleProcess.Kill(process);
                await process.WaitForExitAsync(CancellationToken.None);
            }

            try { await Task.WhenAll(events, log); }
            catch (Exception error) when (IsVerificationError(error))
            {
                result.Failure ??= ServiceProbes.Redact(error.Message, password);
            }
            result.HostExit = process.ExitCode;
            result.ShutdownSeconds = Seconds(stopping);
            if (result.HostPort is { } port)
            {
                try { result.PortClosed = await IsPortClosedAsync(port); }
                catch (Exception error) when (error is SocketException or NetworkInformationException)
                {
                    result.Failure ??= ServiceProbes.Redact(error.Message, password);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (result.Failure is null)
        {
            if (result.ForcedHostKill)
                result.Failure = "The OCI host exceeded the shutdown deadline.";
            else if (result.Events.Any(message => message.Name == "redis-stop-failed"))
                result.Failure = "Redis did not complete protocol shutdown.";
            else if (result.HostExit != 0)
                result.Failure = $"The OCI host exited with code {result.HostExit}. See the guest log.";
            else if (result.PortClosed != true)
                result.Failure = "The host loopback forward did not close.";
        }
        return result;

        async Task ReadEventsAsync()
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    var message = JsonSerializer.Deserialize<HostEvent>(ServiceProbes.Redact(line, password), Web)
                        ?? throw new ProbeException("The child host returned an empty event.");
                    result.Events.Add(message);
                    if (message.Name == "provenance")
                        provenance = message.Detail?.GetProperty("text").GetString();
                    if (message.Name == "forward" && message.Detail is { } detail)
                        forward.TrySetResult(detail.GetProperty("port").GetInt32());
                }
            }
            finally
            {
                forward.TrySetException(new ProbeException("The LeanSteady host stopped before creating the forward."));
            }
        }

        async Task ReadLogAsync()
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                await guestLog.WriteLineAsync(ServiceProbes.Redact(line, password));
                await guestLog.FlushAsync();
            }
        }
    }

    private static bool IsVerificationError(Exception error) => error is IOException or InvalidDataException or SocketException or
        HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException;

    private static async Task<bool> IsPortClosedAsync(int port)
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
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
            return !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(listener => listener.Port == port &&
                    (listener.Address.Equals(IPAddress.Loopback) || listener.Address.Equals(IPAddress.Any)));
        }
    }

    private static double Seconds(Stopwatch stopwatch) => Math.Round(stopwatch.Elapsed.TotalSeconds, 3);
}

internal sealed record HostEvent(string Name, long ElapsedMs, long WorkingSetBytes, long PeakWorkingSetBytes,
    long PrivateBytes, JsonElement? Detail);

internal sealed class ServiceResult(object launch)
{
    public object Launch { get; } = launch;
    public List<HostEvent> Events { get; } = [];
    public int? HostPort { get; set; }
    public JsonElement? Readiness { get; set; }
    public double? ReadySeconds { get; set; }
    public JsonElement? Check { get; set; }
    public BinaryProof? Binary { get; set; }
    public string? Failure { get; set; }
    public bool ForcedHostKill { get; set; }
    public int HostExit { get; set; }
    public double ShutdownSeconds { get; set; }
    public bool? PortClosed { get; set; }
    public long PeakWorkingSetBytes => Events.Count == 0 ? 0 : Events.Max(message => message.PeakWorkingSetBytes);
    public long PrivateBytes => Events.Count == 0 ? 0 : Events.Max(message => message.PrivateBytes);
    public bool Passed => Check is not null && Binary is not null && Failure is null && !ForcedHostKill && HostExit == 0 &&
        PortClosed is true && Events.Any(message => message.Name == "session-disposed") &&
        Events.Any(message => message.Name == "guest-exit" && message.Detail is { } detail &&
            detail.GetProperty("exit").GetInt32() == 0 && detail.GetProperty("requested").GetBoolean()) &&
        !Events.Any(message => message.Name == "redis-stop-failed");
}
