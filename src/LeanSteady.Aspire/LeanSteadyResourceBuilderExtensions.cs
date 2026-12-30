using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Aspire.Hosting;

/// <summary>Adds temporary LeanSteady guest services to a local Aspire AppHost.</summary>
public static class LeanSteadyResourceBuilderExtensions
{
    /// <summary>Adds an authenticated Redis guest and enables the Redis PING readiness check.</summary>
    /// <param name="builder">The Aspire application builder.</param>
    /// <param name="name">The resource name and default connection string name.</param>
    /// <returns>The resource builder for use with <c>WithReference</c> and <c>WaitFor</c>.</returns>
    public static IResourceBuilder<LeanSteadyRedisResource> AddLeanSteadyRedis(
        this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        string runner = ResolveRunner(builder, name);
        var password = AddSessionPassword(builder, name);
        var redis = new LeanSteadyRedisResource(name, runner, password.Resource);
        return AddGuest(builder, redis, "redis", LeanSteadyRedisResource.EndpointName, "REDIS_HOST_PORT",
            "REDIS_GUEST_PASSWORD", password, new RedisPingHealthCheck(redis.PrimaryEndpoint, password.Resource));
    }

    /// <summary>Adds a PostgreSQL guest and enables the authenticated SQL readiness check.</summary>
    /// <param name="builder">The Aspire application builder.</param>
    /// <param name="name">The resource name and default connection string name.</param>
    /// <returns>The resource builder for use with <c>WithReference</c> and <c>WaitFor</c>.</returns>
    public static IResourceBuilder<LeanSteadyPostgresResource> AddLeanSteadyPostgres(
        this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        string runner = ResolveRunner(builder, name);
        var password = AddSessionPassword(builder, name);
        var postgres = new LeanSteadyPostgresResource(name, runner, password.Resource);
        return AddGuest(builder, postgres, "postgres", LeanSteadyPostgresResource.EndpointName, "POSTGRES_HOST_PORT",
            "POSTGRES_GUEST_PASSWORD", password, new PostgresSqlHealthCheck(postgres.PrimaryEndpoint, password.Resource));
    }

    private static IResourceBuilder<T> AddGuest<T>(IDistributedApplicationBuilder builder, T resource, string service,
        string endpointName, string portVariable, string passwordVariable, IResourceBuilder<ParameterResource> password,
        IHealthCheck check) where T : ExecutableResource
    {
        // Let DCP finish stopping the guest processes before the AppHost exits.
        builder.Configuration["DcpPublisher:WaitForResourceCleanup"] ??= "true";
        var shutdown = new GuestShutdownAnnotation();
        builder.Services.AddHostedService<GuestShutdownService>();
        string checkName = $"leansteady-{resource.Name}";
        builder.Services.AddHealthChecks().AddCheck(checkName, check);
        var guest = builder.AddResource(resource)
            .WithAnnotation(shutdown)
            .WithArgs(service)
            .WithEnvironment(passwordVariable, password)
            .WithEnvironment("LEANSTEADY_ASPIRE_SHUTDOWN_PIPE", shutdown.PipeName)
            .WithEndpoint(name: endpointName, scheme: "tcp", env: portVariable, isProxied: false)
            .WithEndpoint(endpointName, endpoint => endpoint.TargetHost = "127.0.0.1")
            .WithHealthCheck(checkName);

        if (Environment.GetEnvironmentVariable("LEANSTEADY_ASPIRE_CACHE") is string cache && !string.IsNullOrWhiteSpace(cache))
            guest.WithEnvironment("LEANSTEADY_ASPIRE_CACHE", Path.GetFullPath(cache, builder.AppHostDirectory));
        if (Environment.GetEnvironmentVariable("LEANSTEADY_ASPIRE_ASSET_DIRECTORY") is string assets && !string.IsNullOrWhiteSpace(assets))
            guest.WithEnvironment("LEANSTEADY_ASPIRE_ASSET_DIRECTORY", Path.GetFullPath(assets, builder.AppHostDirectory));

        return guest;
    }

    private static IResourceBuilder<ParameterResource> AddSessionPassword(IDistributedApplicationBuilder builder, string name)
        => builder.AddParameter($"{name}-password", RandomNumberGenerator.GetHexString(48, lowercase: true), secret: true);

    private static string ResolveRunner(IDistributedApplicationBuilder builder, string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!builder.ExecutionContext.IsRunMode)
            throw new NotSupportedException("LeanSteady Aspire resources support local AppHost execution only.");
        string? rid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
            Architecture.X64 when OperatingSystem.IsLinux() => "linux-x64",
            Architecture.Arm64 when OperatingSystem.IsLinux() => "linux-arm64",
            Architecture.X64 when OperatingSystem.IsMacOS() => "osx-x64",
            Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
            _ => null
        };
        string runtimeIdentifier = RuntimeInformation.RuntimeIdentifier;
        if (rid is null || runtimeIdentifier.StartsWith("linux-musl", StringComparison.Ordinal) ||
            runtimeIdentifier.StartsWith("alpine.", StringComparison.Ordinal) || runtimeIdentifier.StartsWith("alpine-", StringComparison.Ordinal))
        {
            throw new PlatformNotSupportedException(
                $"LeanSteady Aspire does not support '{runtimeIdentifier}' ({RuntimeInformation.ProcessArchitecture}). " +
                "Use a Windows x64, glibc Linux x64 or ARM64, or macOS x64 or ARM64 .NET process.");
        }

        string runnerName = OperatingSystem.IsWindows() ? "LeanSteady.Aspire.Runner.exe" : "LeanSteady.Aspire.Runner";
        string runner = Path.Combine(AppContext.BaseDirectory, "leansteady-runner", rid, runnerName);
        if (!File.Exists(runner))
            throw new FileNotFoundException($"The LeanSteady guest runner for '{rid}' is missing. Build the AppHost with the LeanSteady.Aspire package reference.", runner);

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                UnixFileMode mode = File.GetUnixFileMode(runner);
                // Some package extraction and file copying paths do not preserve executable bits.
                if (!mode.HasFlag(UnixFileMode.UserExecute))
                    File.SetUnixFileMode(runner, mode | UnixFileMode.UserExecute);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Could not make the LeanSteady runner executable at '{runner}'. Set its user execute permission or build in a writable directory.", exception);
            }
        }

        return runner;
    }
}
