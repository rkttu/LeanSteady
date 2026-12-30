using LeanSteady.Sdk;
using System.Security.Cryptography;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, key) =>
{
    key.Cancel = true;
    cancellation.Cancel();
};

switch (args)
{
    case ["prepare", string staging]:
        staging = Path.GetFullPath(staging);
        Directory.CreateDirectory(staging);
        using (var gate = new FileStream(Path.Combine(staging, ".asset-builder.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None))
        {
            await GuestAssets.PrepareAsync(staging, cancellation.Token);
            await PostgresAssets.PrepareForGuestAsync(staging, useTemplate: true, cancellation.Token);
        }
        break;
    case ["audit", string image, string seed, string kernelDirectory]:
        await AuditAsync(Path.GetFullPath(image), Path.GetFullPath(seed), Path.GetFullPath(kernelDirectory), cancellation.Token);
        break;
    case ["audit-fresh", string image, string kernelDirectory]:
        await AuditAsync(Path.GetFullPath(image), seed: null, Path.GetFullPath(kernelDirectory), cancellation.Token);
        break;
    default:
        Console.Error.WriteLine("Use prepare <staging>, audit <rootfs tar> <template tar> <kernel directory>, " +
            "or audit-fresh <rootfs tar> <kernel directory>.");
        return 2;
}

return 0;

static async Task AuditAsync(string image, string? seed, string kernelDirectory, CancellationToken token)
{
    const string script = """
        set -eu
        test "$(id -u postgres)" = 70
        install -d -m 700 -o postgres -g postgres /tmp/leansteady-postgres
        tar --numeric-owner -xf - -C /tmp/leansteady-postgres
        data=/tmp/leansteady-postgres/data
        test ! -e "$data/postmaster.pid"
        awk '/^[[:space:]]*host/ { found=1; if ($NF != "reject") exit 1 } END { if (!found) exit 1 }' "$data/pg_hba.conf"
        {
          printf '%s\n' "SELECT 'seed-role-ok' WHERE (SELECT count(*) FROM pg_authid WHERE rolcanlogin)=1 AND EXISTS (SELECT FROM pg_authid WHERE rolname='postgres' AND rolcanlogin AND rolpassword IS NULL);"
          printf '%s\n' "SELECT 'seed-databases-ok' WHERE (SELECT array_agg(datname::text ORDER BY datname COLLATE \"C\") FROM pg_database)=ARRAY['postgres','template0','template1'];"
          printf '%s\n' "SELECT 'seed-schema-ok' WHERE NOT EXISTS (SELECT FROM pg_class WHERE relnamespace = 'public'::regnamespace);"
        } | su -s /bin/sh -c '/usr/libexec/postgresql18/postgres --single -D /tmp/leansteady-postgres/data postgres' postgres >/tmp/seed-audit 2>&1 ||
          { cat /tmp/seed-audit >&2; exit 1; }
        if grep -Eq '(^|[[:space:]])(ERROR|FATAL|PANIC):' /tmp/seed-audit ||
           ! grep -q ' = "seed-role-ok"' /tmp/seed-audit ||
           ! grep -q ' = "seed-databases-ok"' /tmp/seed-audit ||
           ! grep -q ' = "seed-schema-ok"' /tmp/seed-audit; then
          cat /tmp/seed-audit >&2
          exit 1
        fi
        printf '%s\n' 'Template audit passed for the default roles, databases, public schema and host authentication.'
        """;
    await using var kernel = await LeanSteadyKernel.CompileAsync(kernelDirectory, Console.WriteLine, token);
    using var output = Console.OpenStandardOutput();
    using var error = Console.OpenStandardError();
    await using var guest = await kernel.BootRootfsArchiveAsync(image, 384, console: output,
        startupTimeout: TimeSpan.FromMinutes(2), cancellationToken: token);
    if (seed is null)
    {
        string password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        await PostgresCluster.ConfigureFromArchiveAsync(guest, password, template: null, output, error, token);
        await PostgresServer.ControlAsync(guest, "start", output, error, token, includeServerLog: true);
        await PostgresServer.ControlAsync(guest, "stop", output, error, token);
        Console.WriteLine("Fresh initialization audit passed for startup and graceful shutdown.");
        return;
    }
    await using var input = File.OpenRead(seed);
    int exit = await guest.RunAsync("/bin/sh", ["-ec", script], input, output, error, cancellationToken: token);
    if (exit != 0) throw new InvalidDataException($"PostgreSQL template audit returned exit code {exit}.");
}
