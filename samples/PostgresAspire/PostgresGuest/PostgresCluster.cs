using System.Text;
using LeanSteady.Sdk;

internal static class PostgresCluster
{
    private const string Setup = """
        set -eu
        test "$(uname -m)" = aarch64
        test "$(cat /proc/sys/kernel/randomize_va_space)" = 2
        test "$(id -u postgres)" = 70
        printf 'Guest Linux %s, ASLR=2, interpreter, PostgreSQL Unix UID %s\n' "$(uname -mr)" "$(id -u postgres)"
        mkdir -p /dev/shm
        if ! grep -q ' /dev/shm ' /proc/mounts; then
          mount -t tmpfs -o nosuid,nodev,mode=1777,size=64m tmpfs /dev/shm
        fi
        install -d -m 700 -o postgres -g postgres /tmp/leansteady-postgres
        """;

    private const string Fresh = """
        set -eu
        file=/tmp/leansteady-postgres/init-password
        umask 077
        IFS= read -r password
        printf '%s\n' "$password" >"$file"
        unset password
        chown postgres:postgres "$file"
        trap 'rm -f "$file"' EXIT
        su -s /bin/sh -c '/usr/libexec/postgresql18/initdb -D /tmp/leansteady-postgres/data -U postgres \
          --auth-local=scram-sha-256 --auth-host=scram-sha-256 --pwfile=/tmp/leansteady-postgres/init-password \
          --locale=C --encoding=UTF8' postgres
        """;

    private const string Seed = """
        set -eu
        exec su -s /bin/sh -c '/usr/libexec/postgresql18/initdb -D /tmp/leansteady-postgres/data -U postgres \
          --auth-local=peer --auth-host=reject --locale=C --encoding=UTF8' postgres
        """;

    private const string Provision = """
        set -eu
        base=/tmp/leansteady-postgres/data
        umask 077
        IFS= read -r password
        # Single-user mode never opens a PostgreSQL listener. Keep SQL containing the password out of logs.
        result=/tmp/leansteady-postgres/provision-result
        trap 'rm -f "$result"' EXIT
        {
          printf "ALTER ROLE postgres PASSWORD '%s';\n" "$password"
          printf "SELECT 'sample-role-ready' WHERE EXISTS (SELECT FROM pg_authid WHERE rolname='postgres' AND rolpassword LIKE 'SCRAM-SHA-256$%%');\n"
        } | su -s /bin/sh -c '/usr/libexec/postgresql18/postgres --single -D /tmp/leansteady-postgres/data \
             -c log_min_error_statement=panic -c password_encryption=scram-sha-256 postgres' postgres >"$result" 2>&1
        unset password
        if grep -Eq '(^|[[:space:]])(ERROR|FATAL|PANIC):' "$result" ||
           ! grep -q 'sample-role-ready' "$result"; then
          echo 'Failed to provision the fresh SCRAM credential in single-user mode.' >&2
          exit 1
        fi
        cat >"$base/pg_hba.conf.new" <<'HBA'
        local all all scram-sha-256
        host all all 127.0.0.1/32 scram-sha-256
        host all all ::1/128 scram-sha-256
        local replication all scram-sha-256
        host replication all 127.0.0.1/32 scram-sha-256
        host replication all ::1/128 scram-sha-256
        HBA
        chown postgres:postgres "$base/pg_hba.conf.new"
        mv "$base/pg_hba.conf.new" "$base/pg_hba.conf"
        """;

    public static async Task ConfigureAsync(LeanSteadySession guest, string password, string? template,
        Stream output, Stream error, CancellationToken token)
    {
        await using var source = template is null ? null : File.OpenRead(template);
        await ConfigureFromArchiveAsync(guest, password, source, output, error, token);
    }

    public static async Task ConfigureFromArchiveAsync(LeanSteadySession guest, string password, Stream? template,
        Stream output, Stream error, CancellationToken token)
    {
        await RunAsync(guest, Setup, null, output, error, token);
        using var secret = new MemoryStream(Encoding.ASCII.GetBytes(password + "\n"));
        if (template is null)
        {
            Mark("initdb-start");
            await RunAsync(guest, Fresh, secret, output, error, token);
            Mark("initdb-end");
            return;
        }

        Mark("restore-start");
        await RunAsync(guest, "exec tar --numeric-owner -xf - -C /tmp/leansteady-postgres", template, output, error, token);
        Mark("restore-end");
        Mark("credentials-start");
        await RunAsync(guest, Provision, secret, output, error, token);
        Mark("credentials-end");
    }

    public static async Task CreateTemplateAsync(LeanSteadySession guest, Stream archive, Stream report,
        Stream error, CancellationToken token)
    {
        await RunAsync(guest, Setup, null, report, error, token);
        Mark("template-initdb-start");
        await RunAsync(guest, Seed, null, report, error, token);
        Mark("template-initdb-end");
        await RunAsync(guest, "exec tar -cf - -C /tmp/leansteady-postgres data", null, archive, error, token);
    }

    public static void Mark(string phase)
    {
        if (Environment.GetEnvironmentVariable("POSTGRES_GUEST_PROFILE") == "1")
            Console.WriteLine($"PG_PROFILE {phase} {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
    }

    private static async Task RunAsync(LeanSteadySession guest, string script, Stream? input, Stream output, Stream error,
        CancellationToken token)
    {
        int exit = await guest.RunAsync("/bin/sh", ["-ec", script], input, output, error, cancellationToken: token);
        if (exit != 0) throw new InvalidOperationException($"Guest PostgreSQL cluster setup failed (exit {exit}).");
    }
}
