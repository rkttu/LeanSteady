using System.Globalization;
using System.Net.Sockets;
using System.Text;
using LeanSteady.Sdk.Oci;

namespace LeanSteady.Sdk;

/// <summary>Runs an OCI image's configured process in a session-local Linux guest.</summary>
public static class LeanSteadyOciRunner
{
    private const string BusyBox = "/run/kw-lower/bin/busybox";
    private const string AccountRead = """
        if [ -f "$1" ]; then exec /run/kw-lower/bin/busybox head -c 1048577 -- "$1"; fi
        """;
    private const string CreateWorkingDirectory = """
        if [ -d "$1" ]; then exit 0; fi
        /run/kw-lower/bin/busybox mkdir -p -- "$1" &&
            exec /run/kw-lower/bin/busybox chown -- "$2" "$1"
        """;
    private const string DefaultPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    // Indexed by the ARM64 Linux signal numbers supported by kwtty v1.
    private static readonly string[] Signals =
    [
        "", "HUP", "INT", "QUIT", "ILL", "TRAP", "ABRT", "BUS", "FPE", "KILL", "USR1", "SEGV", "USR2",
        "PIPE", "ALRM", "TERM", "", "CHLD", "CONT", "STOP", "TSTP", "TTIN", "TTOU", "URG", "XCPU", "XFSZ",
        "VTALRM", "PROF", "WINCH", "IO", "PWR", "SYS"
    ];

    /// <summary>Runs an image and returns its process exit code. Cancellation stops the guest and disposes its listeners.</summary>
    /// <param name="kernel">A compiled LeanSteady kernel.</param>
    /// <param name="image">A verified Linux ARM64 OCI image.</param>
    /// <param name="command">Arguments replacing the image Cmd. The image Entrypoint remains in force.</param>
    /// <param name="environment">Environment overrides. A null value removes a variable.</param>
    /// <param name="ports">Host and guest TCP port pairs. Host port zero requests a free loopback port.</param>
    /// <param name="standardOutput">Optional destination for the process stdout.</param>
    /// <param name="standardError">Optional destination for the process stderr.</param>
    /// <param name="report">Optional destination for listener addresses.</param>
    /// <param name="cancellationToken">Stops the OCI process with the image's stop signal, then closes the guest.</param>
    public static async Task<int> RunAsync(LeanSteadyKernel kernel, OciImage image,
        IReadOnlyList<string>? command = null, IReadOnlyDictionary<string, string?>? environment = null,
        IReadOnlyList<(int HostPort, int GuestPort)>? ports = null, Stream? standardOutput = null,
        Stream? standardError = null, Action<string>? report = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(image);
        if (standardOutput is { CanWrite: false }) throw new ArgumentException("The stream must be writable.", nameof(standardOutput));
        if (standardError is { CanWrite: false }) throw new ArgumentException("The stream must be writable.", nameof(standardError));
        var config = image.RuntimeConfig;
        string[] program = [.. config.Entrypoint, .. (command is { Count: > 0 } ? command : config.Cmd)];
        if (program.Length == 0 || string.IsNullOrEmpty(program[0]))
            throw new InvalidDataException("The image has no command. Supply a command after the image name.");
        if (program.Any(argument => argument is null || argument.Contains('\0')))
            throw new ArgumentException("Image command arguments cannot contain NUL.");

        string workingDirectory = config.WorkingDir.Length == 0 ? "/" : config.WorkingDir;
        if (workingDirectory[0] != '/' || workingDirectory.Contains('\0'))
            throw new InvalidDataException("Image WorkingDir must be an absolute Linux path.");
        string stopSignal = ParseSignal(config.StopSignal);
        var variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = DefaultPath };
        foreach (string item in config.Env)
        {
            int separator = item.IndexOf('=');
            if (separator < 1 || item.Contains('\0'))
                throw new InvalidDataException("Image Env entries must use KEY=VALUE without NUL.");
            variables[item[..separator]] = item[(separator + 1)..];
        }
        var mappings = ports?.ToArray() ?? [];
        var hostPorts = new HashSet<int>();
        foreach (var (hostPort, guestPort) in mappings)
        {
            if (hostPort is < 0 or > ushort.MaxValue || guestPort is < 1 or > ushort.MaxValue)
                throw new ArgumentException("Port mappings require host ports from 0 to 65535 and guest ports from 1 to 65535.");
            if (hostPort != 0 && !hostPorts.Add(hostPort))
                throw new ArgumentException($"Host port {hostPort} appears more than once.");
        }
        var overrides = environment?.ToArray() ?? [];
        foreach (var (key, value) in overrides)
        {
            if (string.IsNullOrEmpty(key) || key.Contains('=') || key.Contains('\0') || value?.Contains('\0') == true)
                throw new ArgumentException("Environment overrides require a nonempty key and cannot contain NUL.", nameof(environment));
        }

        cancellationToken.ThrowIfCancellationRequested();
        string archive = Path.Combine(Path.GetTempPath(), $"leansteady-oci-{Guid.NewGuid():N}.tar");
        try
        {
            await OciLayerMerger.MergeAsync(image.Layers, archive, cancellationToken).ConfigureAwait(false);
            await using var session = await kernel.BootOciRootfsAsync(archive, cancellationToken).ConfigureAwait(false);
            var identity = await ResolveIdentityAsync(session, config.User, cancellationToken).ConfigureAwait(false);
            string uid = Number(identity.Uid);
            string gid = Number(identity.Gid);
            if (identity.Home.Length > 0) variables.TryAdd("HOME", identity.Home);
            foreach (var (key, value) in overrides)
            {
                if (value is null) variables.Remove(key);
                else variables[key] = value;
            }

            if (workingDirectory != "/" &&
                await session.RunAsync(BusyBox, ["sh", "-c", CreateWorkingDirectory, "leansteady-workdir", workingDirectory, $"{uid}:{gid}"],
                    cancellationToken: cancellationToken).ConfigureAwait(false) != 0)
                throw new IOException("Could not create the image's working directory.");

            var boundPorts = new List<LeanSteadyTcpForward>(mappings.Length);
            foreach (var (hostPort, guestPort) in mappings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    boundPorts.Add(session.ForwardTcp(guestPort, hostPort));
                }
                catch (SocketException ex)
                {
                    throw new IOException($"Could not listen on 127.0.0.1:{hostPort} for guest TCP port {guestPort}: {ex.Message}", ex);
                }
            }
            foreach (var forward in boundPorts)
                report?.Invoke($"Forwarding 127.0.0.1:{forward.HostPort} to guest TCP port {forward.GuestPort}.");

            string[] arguments =
            [
                uid, gid, workingDirectory,
                Number(identity.Groups.Length), Number(variables.Count),
                .. identity.Groups.Select(Number),
                .. variables.Select(variable => $"{variable.Key}={variable.Value}"),
                "", .. program
            ];
            return await session.RunOciProcessAsync(arguments, stopSignal, standardOutput, standardError, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    private static string ParseSignal(string value)
    {
        if (value.Length == 0) return "TERM";
        string signal = value.StartsWith("SIG", StringComparison.Ordinal) ? value[3..] : value;
        if (int.TryParse(signal, NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
            number > 0 && number < Signals.Length)
            signal = Signals[number];
        if (signal.Length > 0 && Array.IndexOf(Signals, signal) >= 0) return signal;
        throw new NotSupportedException("The image specifies a StopSignal unsupported by the prepared guest.");
    }

    private static async Task<ProcessIdentity> ResolveIdentityAsync(LeanSteadySession session, string user,
        CancellationToken cancellationToken)
    {
        string[] parts = user.Split(':');
        if (parts.Length > 2 || (parts.Length == 2 && (parts[0].Length == 0 || parts[1].Length == 0)) || user.Contains('\0'))
            throw new InvalidDataException("Image User must specify a user name or UID, optionally followed by :GROUP or :GID.");

        string userName = parts[0];
        bool numericUser = TryId(userName, out uint uid) || userName.Length == 0;
        uint gid = 0;
        string home = uid == 0 ? "/root" : "/";
        string? accountName = null;
        foreach (string[] fields in await ReadAccountFileAsync(session, "/etc/passwd", cancellationToken).ConfigureAwait(false))
        {
            if (fields.Length < 7 || !TryId(fields[2], out uint accountUid) || !TryId(fields[3], out uint accountGid))
                continue;
            if (numericUser ? uid != accountUid : userName != fields[0]) continue;
            uid = accountUid;
            gid = accountGid;
            home = fields[5];
            accountName = fields[0];
            break;
        }
        if (!numericUser && accountName is null)
            throw new InvalidDataException("The image's configured user is missing from /etc/passwd.");

        uint[] groups = [];
        if (parts.Length == 2 && TryId(parts[1], out uint groupId))
        {
            gid = groupId;
        }
        else if (parts.Length == 2 || accountName is not null)
        {
            var members = new HashSet<uint>();
            bool foundGroup = false;
            foreach (string[] fields in await ReadAccountFileAsync(session, "/etc/group", cancellationToken).ConfigureAwait(false))
            {
                if (fields.Length < 4 || !TryId(fields[2], out groupId)) continue;
                if (parts.Length == 2)
                {
                    if (fields[0] != parts[1]) continue;
                    gid = groupId;
                    foundGroup = true;
                    break;
                }
                if (groupId != gid && fields[3].Split(',').Contains(accountName, StringComparer.Ordinal))
                    members.Add(groupId);
            }
            if (parts.Length == 2 && !foundGroup)
                throw new InvalidDataException("The image's configured group is missing from /etc/group.");
            groups = [.. members];
        }
        return new ProcessIdentity(uid, gid, groups, home);
    }

    private static async Task<IEnumerable<string[]>> ReadAccountFileAsync(LeanSteadySession session, string path,
        CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        int exitCode = await session.RunAsync(BusyBox, ["sh", "-c", AccountRead, "leansteady-account", path],
            standardOutput: output, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (exitCode != 0 || output.Length > 1024 * 1024)
            throw new InvalidDataException($"The guest account file {path} could not be read within the size limit.");
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line[0] != '#')
            .Select(line => line.TrimEnd('\r').Split(':'));
    }

    private static bool TryId(string value, out uint id) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id < uint.MaxValue;

    private static string Number(uint value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed record ProcessIdentity(uint Uid, uint Gid, uint[] Groups, string Home);
}
