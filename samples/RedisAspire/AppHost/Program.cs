using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;

var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = args, DisableDashboard = true });
builder.Configuration["DcpPublisher:WaitForResourceCleanup"] = "true";
string directory = builder.Configuration["RedisGuest:Artifacts"]
    ?? Path.Combine(builder.AppHostDirectory, "..", "..", "..", ".artifacts", "redis-aspire-prepared");
directory = Path.GetFullPath(directory, builder.AppHostDirectory);
using var assetsLock = ArtifactFiles.OpenLock(directory, write: false);
string executable = await PreparedRunner.ResolveAsync(directory, CancellationToken.None);

var guest = builder.AddExecutable("redis-guest", executable, Path.GetDirectoryName(executable)!)
    .WithEnvironment("REDIS_GUEST_ARTIFACTS", directory)
    .WithEndpoint(name: "redis", scheme: "tcp", env: "REDIS_HOST_PORT", isProxied: false);
if (builder.Configuration["RedisGuest:MemoryMiB"] is string memoryMiB)
    guest.WithEnvironment("REDIS_GUEST_RAM_MIB", memoryMiB);
var redisEndpoint = guest.GetEndpoint("redis");
builder.Services.AddHealthChecks().AddCheck("redis-ping", new RedisPingHealthCheck(redisEndpoint));
guest.WithHealthCheck("redis-ping");
guest.OnResourceReady((_, _, _) =>
{
    Console.WriteLine($"Redis PING returned PONG at 127.0.0.1:{redisEndpoint.Port}.");
    return Task.CompletedTask;
});

var redis = builder.AddConnectionString("redis", ReferenceExpression.Create($"127.0.0.1:{redisEndpoint.Property(EndpointProperty.Port)}"));
var web = builder.AddProject<Projects.Web>("web", launchProfileName: null)
    .WithHttpEndpoint(name: "http", isProxied: false);
var webEndpoint = web.GetEndpoint("http");
web.WithEnvironment("ASPNETCORE_URLS", ReferenceExpression.Create($"http://127.0.0.1:{webEndpoint.Property(EndpointProperty.Port)}"))
    .WithReference(redis)
    .WaitFor(guest)
    .WithHttpHealthCheck("/health")
    .OnResourceReady((_, _, _) =>
    {
        Console.WriteLine($"Web ready. POST http://127.0.0.1:{webEndpoint.Port}/redis/roundtrip");
        return Task.CompletedTask;
    });

await builder.Build().RunAsync();
