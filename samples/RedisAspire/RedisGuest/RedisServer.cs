using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LeanSteady.Sdk;

internal static class RedisServer
{
    public const int Port = 6379;

    private const string StoreAcl = """
        set -eu
        umask 077
        exec /bin/cat > /tmp/leansteady-redis.acl
        """;

    private const string Start = """
        set -eu
        test "$(uname -m)" = aarch64
        test "$(cat /proc/sys/kernel/randomize_va_space)" = 2
        printf 'Guest Linux %s, ASLR=%s, interpreter, Redis pid=%s\n' "$(uname -mr)" "$(cat /proc/sys/kernel/randomize_va_space)" "$$"
        port="$1"
        shift
        exec /usr/bin/redis-server --bind 127.0.0.1 --port "$port" --protected-mode yes --save "" --appendonly no \
          --maxmemory 64mb --maxmemory-policy noeviction --dir /tmp "$@"
        """;

    public static async Task ConfigureAuthenticationAsync(LeanSteadySession guest, string password, CancellationToken token)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(password);
        try
        {
            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            using var rules = new MemoryStream(Encoding.ASCII.GetBytes($"user default on #{hash} ~* &* +@all\n"));
            int exit = await guest.RunAsync("/bin/sh", ["-ec", StoreAcl], rules, cancellationToken: token);
            if (exit != 0)
                throw new InvalidOperationException($"Guest Redis ACL configuration failed (exit {exit}).");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static Task<int> RunAsync(LeanSteadySession guest, bool authenticate, Stream output, Stream error,
        CancellationToken token)
    {
        List<string> arguments = ["-ec", Start, "redis-guest", Port.ToString(CultureInfo.InvariantCulture)];
        if (authenticate)
            arguments.AddRange(["--aclfile", "/tmp/leansteady-redis.acl"]);
        return guest.RunAsync("/bin/sh", arguments, standardOutput: output, standardError: error, cancellationToken: token);
    }
}
