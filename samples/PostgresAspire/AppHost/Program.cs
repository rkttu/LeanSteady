using System.Security.Cryptography;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = args, DisableDashboard = true });
builder.Configuration["DcpPublisher:WaitForResourceCleanup"] = "true";
string directory = Path.GetFullPath(builder.Configuration["PostgresGuest:Artifacts"] ??
    Path.Combine(builder.AppHostDirectory, "..", "..", "..", ".artifacts", "postgres-aspire"), builder.AppHostDirectory);
if (!File.Exists(Path.Combine(directory, "postgres-rootfs.json")))
    throw new InvalidOperationException($"Prepare the PostgreSQL guest first with Prepare.ps1. Expected assets in '{directory}'.");

string password = RandomNumberGenerator.GetHexString(48, lowercase: true);
var guest = builder.AddProject<Projects.PostgresGuest>("postgres-guest", launchProfileName: null)
    .WithEnvironment("POSTGRES_GUEST_ARTIFACTS", directory)
    .WithEnvironment("POSTGRES_GUEST_PASSWORD", password)
    .WithEndpoint(name: "sql", scheme: "tcp", env: "POSTGRES_HOST_PORT", isProxied: false);
if (builder.Configuration["PostgresGuest:MemoryMiB"] is string memoryMiB)
    guest.WithEnvironment("POSTGRES_GUEST_RAM_MIB", memoryMiB);
if (builder.Configuration["PostgresGuest:Initialization"] is string initialization)
    guest.WithEnvironment("POSTGRES_GUEST_INIT", initialization);
if (builder.Configuration["PostgresGuest:Profile"] == "1")
    guest.WithEnvironment("POSTGRES_GUEST_PROFILE", "1");
var endpoint = guest.GetEndpoint("sql");
builder.Services.AddHealthChecks().AddCheck("postgres-sql", new SqlHealthCheck(endpoint, password));
guest.WithHealthCheck("postgres-sql");
guest.OnResourceReady((_, _, _) =>
{
    Console.WriteLine($"PostgreSQL SQL ready at 127.0.0.1:{endpoint.Port}.");
    return Task.CompletedTask;
});

var connection = builder.AddConnectionString("postgres",
    ReferenceExpression.Create($"Host=127.0.0.1;Port={endpoint.Property(EndpointProperty.Port)};Database=postgres;Username=postgres;Password={password};SSL Mode=Disable"));
var web = builder.AddProject<Projects.Web>("web", launchProfileName: null)
    .WithHttpEndpoint(name: "http", isProxied: false);
var webEndpoint = web.GetEndpoint("http");
web.WithEnvironment("ASPNETCORE_URLS", ReferenceExpression.Create($"http://127.0.0.1:{webEndpoint.Property(EndpointProperty.Port)}"))
    .WithReference(connection).WaitFor(guest).WithHttpHealthCheck("/health")
    .OnResourceReady((_, _, _) =>
    {
        Console.WriteLine($"Web ready. http://127.0.0.1:{webEndpoint.Port}/notes");
        return Task.CompletedTask;
    });

await builder.Build().RunAsync();

internal sealed class SqlHealthCheck(EndpointReference endpoint, string password) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        if (!endpoint.IsAllocated) return HealthCheckResult.Unhealthy("Waiting for the PostgreSQL endpoint.");
        var connectionString = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = endpoint.Port, Database = "postgres", Username = "postgres", Password = password,
            SslMode = SslMode.Disable, Pooling = false, Timeout = 2, CommandTimeout = 2
        };
        try
        {
            await using var connection = new NpgsqlConnection(connectionString.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("SELECT 1", connection);
            return await command.ExecuteScalarAsync(cancellationToken) is 1
                ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("PostgreSQL returned an unexpected result.");
        }
        catch (NpgsqlException)
        {
            return HealthCheckResult.Unhealthy("Waiting for authenticated PostgreSQL SELECT 1.");
        }
        catch (TimeoutException)
        {
            return HealthCheckResult.Unhealthy("PostgreSQL SELECT 1 timed out.");
        }
    }
}
