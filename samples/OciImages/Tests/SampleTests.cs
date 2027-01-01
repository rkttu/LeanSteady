using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LeanSteady.Samples.OciImages;
using LeanSteady.Sdk.Oci;

internal static class SampleTests
{
    private const string WelcomePage = "<title>Welcome to nginx!</title><h1>Welcome to nginx!</h1>";
    private const string FixturePassword = "fixture secret; 값\n";

    internal static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return (nameof(RedisLoopbackProtocol), RedisLoopbackProtocol);
        yield return (nameof(NginxLoopbackWelcomePage), NginxLoopbackWelcomePage);
        yield return (nameof(NginxRejectsUnrelatedHttp200), NginxRejectsUnrelatedHttp200);
        yield return (nameof(PostgresPasswordOnlyOverStdin), PostgresPasswordOnlyOverStdin);
        yield return (nameof(BaselineUsesOrderedArgumentsAndImageIdentity), BaselineUsesOrderedArgumentsAndImageIdentity);
        yield return (nameof(PostgresAdjustmentAddsOnlyOneEnvironmentEntry), PostgresAdjustmentAddsOnlyOneEnvironmentEntry);
        yield return (nameof(BinaryCheckRejectsHostElf), BinaryCheckRejectsHostElf);
        yield return (nameof(BinaryCheckFollowsMergedHardLinkAndVerifiesHash), BinaryCheckFollowsMergedHardLinkAndVerifiesHash);
        yield return (nameof(RedisRejectsOversizedBulkReply), RedisRejectsOversizedBulkReply);
        yield return (nameof(NginxRejectsOversizedPage), NginxRejectsOversizedPage);
        yield return (nameof(PostgresAdjustmentRejectsDuplicateInput), PostgresAdjustmentRejectsDuplicateInput);
    }

    private static async Task RedisLoopbackProtocol()
    {
        await using var service = new LocalServer(2, HandleRedisAsync);
        var ready = await ServiceProbes.RedisAsync(service.Port, full: false);
        Check.Equal("PONG", ready.GetProperty("ping").GetString());
        var probe = await ServiceProbes.RedisAsync(service.Port, full: true);
        Check.Equal("PONG", probe.GetProperty("ping").GetString());
        Check.True(probe.GetProperty("setGet").GetBoolean());
        Check.True(probe.GetProperty("deleted").GetBoolean());
        Check.Equal("fixture", probe.GetProperty("version").GetString());
        await service.Completion;
    }

    private static async Task HandleRedisAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadLineAsync(cancellationToken) is { } header)
        {
            Check.True(header.StartsWith('*') && int.TryParse(header.AsSpan(1), out _));
            int count = int.Parse(header.AsSpan(1));
            var arguments = new string[count];
            for (int index = 0; index < count; index++)
            {
                string? length = await reader.ReadLineAsync(cancellationToken);
                Check.True(length?.StartsWith('$') == true);
                string argument = await reader.ReadLineAsync(cancellationToken) ?? throw new EndOfStreamException();
                Check.Equal(int.Parse(length!.AsSpan(1)), argument.Length);
                arguments[index] = argument;
            }

            string reply;
            switch (arguments)
            {
                case ["PING"]:
                    reply = "+PONG\r\n";
                    break;
                case ["SET", var key, var value, "NX", "EX", "60"] when key.StartsWith("leansteady-oci-probe:", StringComparison.Ordinal):
                    Check.True(values.TryAdd(key, value));
                    reply = "+OK\r\n";
                    break;
                case ["GET", var key] when values.TryGetValue(key, out string? value):
                    reply = $"${value.Length}\r\n{value}\r\n";
                    break;
                case ["DEL", var key] when values.Remove(key):
                    reply = ":1\r\n";
                    break;
                case ["INFO", "SERVER"] when values.Count == 0:
                    const string info = "redis_version:fixture\r\n";
                    reply = $"${info.Length}\r\n{info}\r\n";
                    break;
                default:
                    throw new InvalidDataException("Unexpected Redis fixture request.");
            }

            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), cancellationToken);
        }
    }

    private static async Task NginxLoopbackWelcomePage()
    {
        await using var service = new LocalServer(2, (stream, token) => ServeHttpAsync(stream, WelcomePage, token));
        var ready = await ServiceProbes.NginxAsync(service.Port, full: false);
        Check.Equal(200, ready.GetProperty("httpStatus").GetInt32());
        var probe = await ServiceProbes.NginxAsync(service.Port, full: true);
        Check.True(probe.GetProperty("welcomePage").GetBoolean());
        Check.Equal("nginx/fixture", probe.GetProperty("server").GetString());
        Check.Equal(WelcomePage.Length, probe.GetProperty("bodyBytes").GetInt32());
        await service.Completion;
    }

    private static async Task NginxRejectsUnrelatedHttp200()
    {
        await using var service = new LocalServer(1, (stream, token) => ServeHttpAsync(stream, "Unexpected page.", token));
        await Check.ThrowsAsync<ProbeException>(() => ServiceProbes.NginxAsync(service.Port, full: true), "default welcome page");
        await service.Completion;
    }

    private static async Task PostgresPasswordOnlyOverStdin()
    {
        var real = ServiceProbes.PostgresStartInfo("full", 15432);
        Check.True(real.RedirectStandardInput && !real.UseShellExecute);
        Check.SequenceEqual(new[] { "full", "15432", "postgres", "postgres" }, real.ArgumentList.TakeLast(4));
        Check.True(!real.ArgumentList.Any(argument => argument.Contains(FixturePassword, StringComparison.Ordinal)));
        Check.True(!real.Environment.Values.Any(value => value?.Contains(FixturePassword, StringComparison.Ordinal) == true));

        var result = await ServiceProbes.PostgresAsync(15432, FixturePassword, full: true, processFactory: (mode, port) =>
        {
            Check.Equal("full", mode);
            Check.Equal(15432, port);
            var info = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            };
            info.ArgumentList.Add(typeof(SampleTests).Assembly.Location);
            info.ArgumentList.Add("postgres-stdin-fixture");
            return info;
        });
        Check.True(result.GetProperty("authenticatedSql").GetBoolean());
    }

    internal static async Task<int> RunPostgresChildAsync()
    {
        using var received = new MemoryStream();
        await Console.OpenStandardInput().CopyToAsync(received);
        if (!received.ToArray().AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(FixturePassword)))
        {
            Console.Error.WriteLine("The fixture did not receive the expected UTF-8 stdin bytes.");
            return 1;
        }
        Console.WriteLine("{\"authenticatedSql\":true}");
        return 0;
    }

    private static Task BaselineUsesOrderedArgumentsAndImageIdentity()
    {
        var config = new OciRuntimeConfig(["/entrypoint"], ["server", "argument with spaces", ""],
            ["PATH=/bin", "EXAMPLE=literal=$value"], "/work", "123:456", "SIGQUIT");
        var request = SampleRequest.Create("nginx", config, "rootfs", "kernel", 20, null);
        Check.SequenceEqual(new[] { "/entrypoint", "server", "argument with spaces", "" }, request.Arguments);
        Check.SequenceEqual(config.Env, request.Environment);
        Check.Equal(("/work", "123:456", "SIGQUIT"), (request.WorkingDirectory, request.User, request.StopSignal));
        return Task.CompletedTask;
    }

    private static Task PostgresAdjustmentAddsOnlyOneEnvironmentEntry()
    {
        var config = new OciRuntimeConfig([], ["postgres"], ["PGDATA=/data"], "", "", "");
        var baseline = SampleRequest.Create("postgres", config, "rootfs", "kernel", 20, FixturePassword);
        var adjusted = SampleRequest.Create("postgres", config, "rootfs", "kernel", 20, FixturePassword, postgresScram: true);
        Check.SequenceEqual(baseline.Arguments, adjusted.Arguments);
        Check.SequenceEqual(new[] { "PGDATA=/data", "POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256" }, adjusted.Environment);
        Check.SequenceEqual(new[] { "PGDATA=/data" }, config.Env);
        Check.Equal("/", adjusted.WorkingDirectory);
        Check.Equal("SIGTERM", adjusted.StopSignal);
        return Task.CompletedTask;
    }

    private static async Task BinaryCheckRejectsHostElf()
    {
        using var directory = new TempDirectory();
        string archive = WriteBinaryTar(directory.Path, 0x3e);
        await Check.ThrowsAsync<ProbeException>(() => ServiceProbes.CheckBinaryAsync(archive, Provenance(new string('0', 64))), "AArch64");
    }

    private static async Task BinaryCheckFollowsMergedHardLinkAndVerifiesHash()
    {
        using var directory = new TempDirectory();
        string archive = WriteBinaryTar(directory.Path, 0xb7, hardLink: true);
        string digest = Convert.ToHexStringLower(SHA256.HashData(Elf(0xb7)));
        var result = await ServiceProbes.CheckBinaryAsync(archive, Provenance(digest));
        Check.Equal("/bin/server", result.Path);
        Check.Equal(digest, result.Sha256);
        Check.Equal("AArch64 ELF64", result.Architecture);
        await Check.ThrowsAsync<ProbeException>(() => ServiceProbes.CheckBinaryAsync(archive, Provenance(new string('0', 64))), "match");
    }

    private static async Task RedisRejectsOversizedBulkReply()
    {
        await using var service = new LocalServer(1, async (stream, token) =>
        {
            byte[] expected = "*1\r\n$4\r\nPING\r\n"u8.ToArray();
            byte[] request = new byte[expected.Length];
            await stream.ReadExactlyAsync(request, token);
            Check.SequenceEqual(expected, request);
            await stream.WriteAsync("$65537\r\n"u8.ToArray(), token);
        });
        await Check.ThrowsAsync<ProbeException>(() => ServiceProbes.RedisAsync(service.Port, full: false), "out-of-range");
        await service.Completion;
    }

    private static async Task NginxRejectsOversizedPage()
    {
        string body = WelcomePage + new string(' ', 65_537 - WelcomePage.Length);
        await using var service = new LocalServer(1, (stream, token) => ServeHttpAsync(stream, body, token));
        await Check.ThrowsAsync<ProbeException>(() => ServiceProbes.NginxAsync(service.Port, full: true), "limit");
        await service.Completion;
    }

    private static Task PostgresAdjustmentRejectsDuplicateInput()
    {
        var config = new OciRuntimeConfig([], ["postgres"], ["POSTGRES_INITDB_ARGS=--auth-host=trust"], "", "", "");
        return Check.ThrowsAsync<InvalidDataException>(() =>
        {
            _ = SampleRequest.Create("postgres", config, "rootfs", "kernel", 20, FixturePassword, postgresScram: true);
            return Task.CompletedTask;
        }, "already defines");
    }

    private static string WriteBinaryTar(string directory, byte machine, bool hardLink = false)
    {
        string path = Path.Combine(directory, "image.tar");
        using var writer = new TarWriter(File.Create(path));
        using var bytes = new MemoryStream(Elf(machine));
        writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, hardLink ? "bin/a-target" : "bin/server") { DataStream = bytes });
        if (hardLink)
            writer.WriteEntry(new GnuTarEntry(TarEntryType.HardLink, "bin/server") { LinkName = "bin/a-target" });
        return path;
    }

    private static byte[] Elf(byte machine) => [0x7f, 0x45, 0x4c, 0x46, 2, 1, .. new byte[12], machine, 0];

    private static string Provenance(string digest) => $"resolved=/bin/server\nmachine=aarch64\n{digest}  /bin/server\n";

    private static async Task ServeHttpAsync(NetworkStream stream, string body, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        string? request = await reader.ReadLineAsync(cancellationToken);
        Check.True(request?.StartsWith("GET / HTTP/", StringComparison.Ordinal) == true);
        while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 })
        {
        }

        string reply = $"HTTP/1.1 200 OK\r\nServer: nginx/fixture\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), cancellationToken);
    }

    private sealed class LocalServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(10));

        internal int Port { get; }
        internal Task Completion { get; }

        internal LocalServer(int connections, Func<NetworkStream, CancellationToken, Task> handler)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Completion = ServeAsync(connections, handler);
        }

        private async Task ServeAsync(int connections, Func<NetworkStream, CancellationToken, Task> handler)
        {
            for (int index = 0; index < connections; index++)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await handler(client.GetStream(), _stop.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await Completion;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            finally
            {
                _stop.Dispose();
            }
        }
    }
}
