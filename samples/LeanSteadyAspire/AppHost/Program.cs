using System.Runtime.InteropServices;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
{
    Args = args,
    DisableDashboard = true
});
builder.Configuration["DcpPublisher:WaitForResourceCleanup"] = "true";
bool verify = builder.Configuration["Example:Verify"] == "true";
string services = builder.Configuration["Example:Services"] ?? "both";
if (services is not ("both" or "redis" or "postgres"))
    throw new InvalidOperationException("Example:Services must be both, redis or postgres.");

var web = builder.AddProject<Projects.Web>("web", launchProfileName: null)
    .WithHttpEndpoint(name: "http", isProxied: false);
EndpointReference webEndpoint = web.GetEndpoint("http");
web.WithEnvironment("ASPNETCORE_URLS",
        ReferenceExpression.Create($"http://127.0.0.1:{webEndpoint.Property(EndpointProperty.Port)}"))
    .WithHttpHealthCheck("/health");
if (verify)
    web.WithEnvironment("Example__Verify", "true");

if (services is "both" or "redis")
{
    var redis = builder.AddLeanSteadyRedis("redis");
    web.WithReference(redis).WaitFor(redis);
    AnnounceReady(redis, "redis");
}

if (services is "both" or "postgres")
{
    var postgres = builder.AddLeanSteadyPostgres("postgres");
    web.WithReference(postgres).WaitFor(postgres);
    AnnounceReady(postgres, "sql");
}

AnnounceReady(web, "http");
using var app = builder.Build();
if (verify)
{
    Console.WriteLine($"LeanSteady example host {RuntimeInformation.RuntimeIdentifier}, " +
        $"OS {RuntimeInformation.OSArchitecture}, process {RuntimeInformation.ProcessArchitecture}, " +
        $"runtime {RuntimeInformation.FrameworkDescription}.");
    var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    _ = StopOnInputAsync(lifetime);
}
await app.RunAsync();

static void AnnounceReady<T>(IResourceBuilder<T> resource, string endpointName)
    where T : IResourceWithEndpoints
{
    EndpointReference endpoint = resource.GetEndpoint(endpointName);
    resource.OnResourceReady((_, _, _) =>
    {
        Console.WriteLine($"LeanSteady example {resource.Resource.Name} ready at 127.0.0.1:{endpoint.Port}");
        return Task.CompletedTask;
    });
}

static async Task StopOnInputAsync(IHostApplicationLifetime lifetime)
{
    // Console.In can block synchronously when backed by a redirected pipe.
    if (await Task.Run(Console.ReadLine) is null or "stop")
        lifetime.StopApplication();
}
