using System.Net;
using System.Net.Sockets;
using System.Text;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Aspire.Hosting;

internal sealed class RedisPingHealthCheck(EndpointReference endpoint, ParameterResource password) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        if (!endpoint.IsAllocated)
            return HealthCheckResult.Unhealthy("Waiting for the Redis endpoint.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var token = timeout.Token;

        try
        {
            if (await password.GetValueAsync(token).ConfigureAwait(false) is not { Length: > 0 } value)
                return HealthCheckResult.Unhealthy("Waiting for the Redis session credential.");

            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, token).ConfigureAwait(false);
            using var stream = client.GetStream();
            byte[] auth = Encoding.ASCII.GetBytes(FormattableString.Invariant($"*2\r\n$4\r\nAUTH\r\n${value.Length}\r\n{value}\r\n"));
            await stream.WriteAsync(auth, token).ConfigureAwait(false);
            byte[] response = new byte[7];
            await stream.ReadExactlyAsync(response.AsMemory(0, 5), token).ConfigureAwait(false);
            if (!response.AsSpan(0, 5).SequenceEqual("+OK\r\n"u8))
                return HealthCheckResult.Unhealthy("Redis rejected authentication.");

            await stream.WriteAsync("*1\r\n$4\r\nPING\r\n"u8.ToArray(), token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(response, token).ConfigureAwait(false);
            return response.AsSpan().SequenceEqual("+PONG\r\n"u8)
                ? HealthCheckResult.Healthy("Redis replied to authenticated PING.")
                : HealthCheckResult.Unhealthy("Redis did not return PONG.");
        }
        catch (Exception exception) when (exception is SocketException or IOException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("Waiting for authenticated Redis PING.");
        }
    }
}

internal sealed class PostgresSqlHealthCheck(EndpointReference endpoint, ParameterResource password) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        if (!endpoint.IsAllocated)
            return HealthCheckResult.Unhealthy("Waiting for the PostgreSQL endpoint.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var token = timeout.Token;

        try
        {
            if (await password.GetValueAsync(token).ConfigureAwait(false) is not { Length: > 0 } value)
                return HealthCheckResult.Unhealthy("Waiting for the PostgreSQL session credential.");

            var connectionString = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = endpoint.Port,
                Database = LeanSteadyPostgresResource.DefaultDatabase,
                Username = LeanSteadyPostgresResource.DefaultUsername,
                Password = value,
                SslMode = SslMode.Disable,
                GssEncryptionMode = GssEncryptionMode.Disable,
                Pooling = false,
                Timeout = 2,
                CommandTimeout = 2
            };
            await using var connection = new NpgsqlConnection(connectionString.ConnectionString);
            await connection.OpenAsync(token).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SELECT 1", connection);
            return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is 1
                ? HealthCheckResult.Healthy("PostgreSQL returned 1 after authentication.")
                : HealthCheckResult.Unhealthy("PostgreSQL returned an unexpected result.");
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("Waiting for authenticated PostgreSQL SELECT 1.");
        }
    }
}
