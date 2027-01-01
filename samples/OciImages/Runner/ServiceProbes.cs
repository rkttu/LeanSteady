using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LeanSteady.Samples.OciImages;

internal static class ServiceProbes
{
    private const int BodyLimit = 65_536;
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false
    });

    internal static async Task<JsonElement> RedisAsync(int port, bool full, CancellationToken cancellationToken = default)
    {
        using var timeout = ProbeTimeout(full ? 5 : 3, cancellationToken);
        var token = timeout.Token;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = client.GetStream();
        Require(await RedisCommandAsync(stream, token, "PING") is "+PONG", "Redis PING did not return PONG.");
        if (!full)
            return JsonSerializer.SerializeToElement(new { ping = "PONG" });

        string key = "leansteady-oci-probe:" + Guid.NewGuid().ToString("N");
        string value = Guid.NewGuid().ToString("N");
        Require(await RedisCommandAsync(stream, token, "SET", key, value, "NX", "EX", "60") is "+OK",
            "Redis SET did not create the probe key.");
        try
        {
            object? reply = await RedisCommandAsync(stream, token, "GET", key);
            Require(reply is byte[] stored && stored.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(value)),
                "Redis GET did not return the value written by SET.");
        }
        finally
        {
            Require(await RedisCommandAsync(stream, token, "DEL", key) is 1L, "Redis DEL did not remove the probe key.");
        }
        object? info = await RedisCommandAsync(stream, token, "INFO", "SERVER");
        string? version = info is byte[] bytes
            ? Encoding.ASCII.GetString(bytes).Split("\r\n")
                .FirstOrDefault(line => line.StartsWith("redis_version:", StringComparison.Ordinal))?["redis_version:".Length..]
            : null;
        Require(!string.IsNullOrEmpty(version), "Redis INFO SERVER did not report a version.");
        return JsonSerializer.SerializeToElement(new { ping = "PONG", setGet = true, deleted = true, version });

    }

    private static async Task<object?> RedisCommandAsync(Stream connection, CancellationToken token, params string[] arguments)
    {
        var command = new StringBuilder().Append(CultureInfo.InvariantCulture, $"*{arguments.Length}\r\n");
        foreach (string argument in arguments)
            command.Append(CultureInfo.InvariantCulture, $"${argument.Length}\r\n{argument}\r\n");
        await connection.WriteAsync(Encoding.ASCII.GetBytes(command.ToString()), token);

        var line = new byte[4096];
        for (int count = 0; count < line.Length; count++)
        {
            if (await connection.ReadAsync(line.AsMemory(count, 1), token) == 0)
                break;
            if (line[count] != '\n')
                continue;
            Require(count >= 2 && line[count - 1] == '\r', "Redis returned a truncated RESP line.");
            return line[0] switch
            {
                (byte)'+' => Encoding.ASCII.GetString(line, 0, count - 1),
                (byte)':' => ParseNumber(line.AsSpan(1, count - 2)),
                (byte)'$' => await ReadBulkAsync(ParseNumber(line.AsSpan(1, count - 2))),
                (byte)'-' => throw new ProbeException("Redis rejected a probe command."),
                _ => throw new ProbeException("Redis returned an unsupported RESP value.")
            };
        }
        throw new ProbeException("Redis returned a truncated or oversized RESP line.");

        static long ParseNumber(ReadOnlySpan<byte> value) =>
            long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number)
                ? number : throw new ProbeException("Redis returned an invalid RESP length or integer.");

        async Task<byte[]?> ReadBulkAsync(long size)
        {
            if (size == -1)
                return null;
            Require(size is >= 0 and <= BodyLimit, "Redis returned an out-of-range RESP bulk length.");
            var payload = new byte[(int)size + 2];
            await connection.ReadExactlyAsync(payload, token);
            Require(payload.AsSpan((int)size).SequenceEqual("\r\n"u8), "Redis returned a truncated RESP bulk value.");
            return payload[..(int)size];
        }
    }

    internal static async Task<JsonElement> NginxAsync(int port, bool full, CancellationToken cancellationToken = default)
    {
        using var timeout = ProbeTimeout(full ? 5 : 3, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/");
        request.Headers.ConnectionClose = true;
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Require(response.StatusCode == HttpStatusCode.OK, $"Nginx returned HTTP {(int)response.StatusCode} for GET /.");
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[BodyLimit + 1];
        int size = await body.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token);
        Require(size <= BodyLimit, "Nginx welcome page exceeded the probe limit.");
        Require(buffer.AsSpan(0, size).IndexOf("<title>Welcome to nginx!</title>"u8) >= 0 &&
            buffer.AsSpan(0, size).IndexOf("<h1>Welcome to nginx!</h1>"u8) >= 0,
            "Nginx GET / did not contain the default welcome page.");
        return JsonSerializer.SerializeToElement(new
        {
            httpStatus = (int)response.StatusCode, welcomePage = true, server = response.Headers.Server.ToString(), bodyBytes = size
        });
    }

    internal static ProcessStartInfo PostgresStartInfo(string mode, int port) =>
        SampleProcess.StartInfo("PostgresProbe", mode, port.ToString(CultureInfo.InvariantCulture), "postgres", "postgres");

    internal static async Task<JsonElement> PostgresAsync(int port, string password, bool full,
        CancellationToken cancellationToken = default, Func<string, int, ProcessStartInfo>? processFactory = null)
    {
        using var timeout = ProbeTimeout(full ? 30 : 3, cancellationToken);
        string mode = full ? "full" : "ready";
        using var process = Process.Start((processFactory ?? PostgresStartInfo)(mode, port))
            ?? throw new ProbeException("Could not start the PostgreSQL probe.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.StandardInput.WriteAsync(password.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            string diagnostic = Redact(await stderr, password).Trim();
            Require(process.ExitCode == 0, diagnostic.Length == 0 ? "The PostgreSQL probe exited with an error." : diagnostic);
            using var document = JsonDocument.Parse(Redact(await stdout, password));
            return document.RootElement.Clone();
        }
        finally
        {
            SampleProcess.Kill(process);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
        }
    }

    internal static async Task<BinaryProof> CheckBinaryAsync(string archive, string provenance,
        CancellationToken cancellationToken = default)
    {
        string[] lines = provenance.ReplaceLineEndings("\n").Split('\n');
        string? resolved = lines.FirstOrDefault(line => line.StartsWith("resolved=", StringComparison.Ordinal))?["resolved=".Length..];
        string? checksum = lines.FirstOrDefault(line => line.Length >= 66 && line[64..] == "  " + resolved)?[..64];
        if (resolved is null || !resolved.StartsWith('/') || checksum is null ||
            !checksum.All(c => char.IsAsciiHexDigitLower(c)) || !lines.Contains("machine=aarch64"))
            throw new ProbeException("The guest did not report an AArch64 executable with a resolved path and SHA-256.");

        await using var file = File.OpenRead(archive);
        string? link = null;
        using (var reader = new TarReader(file, leaveOpen: true))
        {
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
            {
                string name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
                if (name != resolved[1..])
                    continue;
                if (entry.DataStream is { } data)
                    return await VerifyBinaryAsync(data);
                if (entry.EntryType == TarEntryType.HardLink)
                    link = entry.LinkName;
                break;
            }
        }
        // The merger emits one regular file per inode. Other names point directly to that entry.
        if (link is not null)
        {
            file.Position = 0;
            using var reader = new TarReader(file, leaveOpen: true);
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
                if (entry.Name == link && entry.DataStream is { } data)
                    return await VerifyBinaryAsync(data);
        }
        throw new ProbeException("The resolved service binary is missing from the merged archive.");

        async Task<BinaryProof> VerifyBinaryAsync(Stream binary)
        {
            byte[] header = new byte[20];
            await binary.ReadExactlyAsync(header, cancellationToken);
            Require(header.AsSpan(0, 6).SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46, 0x02, 0x01 }) &&
                header[18] == 0xb7 && header[19] == 0, "The archive service binary is not an AArch64 ELF64 executable.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(header);
            byte[] block = new byte[128 * 1024];
            int length;
            while ((length = await binary.ReadAsync(block, cancellationToken)) != 0)
                hash.AppendData(block.AsSpan(0, length));
            Require(Convert.ToHexStringLower(hash.GetHashAndReset()) == checksum,
                "The guest executable does not match the verified image archive.");
            return new BinaryProof(resolved, checksum, "AArch64 ELF64");
        }
    }

    internal static string Redact(string text, string? password) => string.IsNullOrEmpty(password)
        ? text : text.Replace(password, "[redacted]", StringComparison.Ordinal);

    private static CancellationTokenSource ProbeTimeout(int seconds, CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        return timeout;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProbeException(message);
    }
}

internal sealed class ProbeException(string message) : IOException(message);
internal sealed record BinaryProof(string Path, string Sha256, string Architecture);
