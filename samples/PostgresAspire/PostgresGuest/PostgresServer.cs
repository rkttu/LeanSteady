using LeanSteady.Sdk;

internal static class PostgresServer
{
    public const int Port = 5432;

    public static async Task ControlAsync(LeanSteadySession session, string action, Stream output, Stream error,
        CancellationToken token, bool includeServerLog = false)
    {
        const string listen = "-o \"-h 127.0.0.1 -p 5432 -k /tmp/leansteady-postgres\"";
        string options = action switch
        {
            "start" => listen,
            "restart" => "-m fast " + listen,
            "stop" => "-m fast",
            "status" => "",
            _ => throw new ArgumentException("Unknown pg_ctl action.", nameof(action))
        };
        string log = action is "start" or "restart" ? "-l /tmp/leansteady-postgres/server.log" : "";
        string command = $"/usr/libexec/postgresql18/pg_ctl -D /tmp/leansteady-postgres/data {log} -w -t 15 {options} {action}";
        int exit = await session.RunAsync("/bin/su", ["-s", "/bin/sh", "-c", command, "postgres"],
            standardOutput: output, standardError: error, cancellationToken: token);
        if (exit == 0) return;
        if (includeServerLog && action != "stop")
            await session.RunAsync("/bin/cat", ["/tmp/leansteady-postgres/server.log"],
                standardOutput: error, standardError: error, cancellationToken: token);
        throw new InvalidOperationException($"Guest pg_ctl {action} failed with exit code {exit}.");
    }
}
