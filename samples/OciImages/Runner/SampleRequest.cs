using LeanSteady.Sdk.Oci;

namespace LeanSteady.Samples.OciImages;

internal sealed record SampleRequest(string Service, string Archive, string KernelDirectory, int MemoryMiB,
    int TimeoutSeconds, string[] Arguments, string[] Environment, string WorkingDirectory, string User,
    string StopSignal, string? Password, bool RedisShutdownCommand)
{
    internal static SampleRequest Create(string service, OciRuntimeConfig config, string archive, string kernel,
        int timeoutSeconds, string? password, bool redisShutdown = false, bool postgresScram = false)
    {
        int memory = service switch
        {
            "redis" => 512,
            "nginx" => 384,
            "postgres" => 1024,
            _ => throw new ArgumentException("Unsupported sample service.", nameof(service))
        };
        string[] environment = [.. config.Env];
        if (service == "postgres" && postgresScram)
        {
            if (environment.Any(item => item.StartsWith("POSTGRES_INITDB_ARGS=", StringComparison.Ordinal)))
                throw new InvalidDataException("The image already defines POSTGRES_INITDB_ARGS.");
            environment = [.. environment, "POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256"];
        }

        return new SampleRequest(service, archive, kernel, memory, timeoutSeconds, [.. config.Entrypoint, .. config.Cmd],
            environment, config.WorkingDir.Length == 0 ? "/" : config.WorkingDir, config.User,
            config.StopSignal.Length == 0 ? "SIGTERM" : config.StopSignal, password, service == "redis" && redisShutdown);
    }
}
