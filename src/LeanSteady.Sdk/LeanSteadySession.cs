using System.Text;
using Wasmtime;

namespace LeanSteady.Sdk;

/// <summary>A running Linux guest with a session-local filesystem.</summary>
public sealed class LeanSteadySession : IAsyncDisposable
{
    private const string InitScript = "set -e\n/bin/mount -t proc proc /proc\n" +
        "/bin/mount -t devtmpfs devtmpfs /dev\n" +
        "/bin/mkdir -p /dev/pts\n/bin/mount -t devpts -o gid=5,mode=620,ptmxmode=666 devpts /dev/pts\n";

    private readonly GuestControl _control = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _lifetime;
    private readonly string _artifactDirectory;
    private readonly RootfsImage? _rootfs;
    private readonly SemaphoreSlim _commands = new(1);
    private readonly object _gate = new();
    private readonly List<LeanSteadyTcpForward> _forwards = new();
    private Task? _disposal;
    private int _sshActive;

    internal LeanSteadySession(KernelBoot.CompiledKernel kernel, string bootDirectory, Stream? console, Action<string> report,
        bool enableNetwork, RootfsImage? rootfs)
    {
        _lifetime = _stop.Token;
        _artifactDirectory = Path.GetDirectoryName(bootDirectory)!;
        _rootfs = rootfs;
        Completion = Task.Factory.StartNew(() => RunGuest(kernel, bootDirectory, console, report, enableNetwork),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Starts a public-key-only SSH and SFTP server in the BusyBox guest and forwards a host loopback port to it.</summary>
    /// <param name="authorizedPublicKey">One OpenSSH public key line, such as the contents of an Ed25519 .pub file.</param>
    /// <param name="hostPort">Port to bind on the host. Zero lets the OS choose a free port.</param>
    /// <param name="cancellationToken">Cancels SSH startup. The session and returned server govern its lifetime.</param>
    public async Task<LeanSteadySshServer> StartSshAsync(string authorizedPublicKey, int hostPort = 0,
        CancellationToken cancellationToken = default)
    {
        if (_rootfs is not null)
        {
            throw new NotSupportedException("StartSshAsync provisions the bundled BusyBox guest. Use ForwardTcp with an SSH server started in the guest.");
        }
        string key = GuestSsh.ValidateKey(authorizedPublicKey);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _sshActive, 1, 0) != 0)
        {
            throw new InvalidOperationException("This Linux session already has an SSH server.");
        }

        LeanSteadyTcpForward? forward = null;
        bool installing = false;
        try
        {
            forward = ForwardTcp(GuestSsh.Port, hostPort);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
            var (archive, hostKey) = await GuestSsh.CreateAsync(_artifactDirectory, key, startup.Token).ConfigureAwait(false);
            using (archive)
            using (var error = new MemoryStream())
            {
                installing = true;
                int exitCode = await RunAsync("/bin/sh", ["-c", GuestSsh.StartScript], archive, standardError: error,
                    cancellationToken: startup.Token).ConfigureAwait(false);
                if (exitCode != 0)
                {
                    throw new IOException($"Guest SSH startup failed (exit {exitCode}). {Encoding.UTF8.GetString(error.ToArray()).TrimEnd()}");
                }
            }
            return new LeanSteadySshServer(forward, hostKey, StopSshAsync);
        }
        catch
        {
            try
            {
                if (forward is not null) await forward.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (installing)
                {
                    try { await StopSshAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
                }
                else
                {
                    Volatile.Write(ref _sshActive, 0);
                }
            }
            throw;
        }
    }

    private async Task StopSshAsync()
    {
        try
        {
            if (_lifetime.IsCancellationRequested) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            int exitCode = await GuestCommand.RunAsync(_control, GuestCommand.CreateOpen("/bin/sh", ["-c", GuestSsh.StopScript], null),
                null, null, null, timeout.Token).ConfigureAwait(false);
            if (exitCode != 0) throw new IOException($"Stopping the guest SSH server failed (exit {exitCode}).");
        }
        catch (Exception ex) when (_lifetime.IsCancellationRequested &&
            ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        finally
        {
            Volatile.Write(ref _sshActive, 0);
        }
    }

    /// <summary>Completes when Linux stops and reports unexpected guest failures.</summary>
    public Task Completion { get; }

    /// <summary>Starts the guest's interactive login shell on a pseudoterminal, with combined output.</summary>
    /// <remarks>The caller owns the output stream. Dispose the terminal to hang up the shell.</remarks>
    public async Task<LeanSteadyTerminal> OpenTerminalAsync(Stream output, ushort columns = 80, ushort rows = 24,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite) throw new ArgumentException("The stream must be writable.", nameof(output));
        ArgumentOutOfRangeException.ThrowIfZero(columns);
        ArgumentOutOfRangeException.ThrowIfZero(rows);

        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        var connection = await GuestCommand.OpenTerminalAsync(_control, columns, rows, opening.Token).ConfigureAwait(false);
        return new LeanSteadyTerminal(connection, output, _lifetime);
    }

    /// <summary>Listens on host loopback and forwards TCP connections to the guest loopback over vsock.</summary>
    /// <param name="guestPort">TCP port of the server in Linux.</param>
    /// <param name="hostPort">TCP port to bind in the host. Zero lets the OS choose a free port.</param>
    public LeanSteadyTcpForward ForwardTcp(int guestPort, int hostPort = 0)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null || _lifetime.IsCancellationRequested, this);
            _forwards.RemoveAll(forward => forward.Completion.IsCompletedSuccessfully);
            var forward = new LeanSteadyTcpForward(_control, guestPort, hostPort, _lifetime);
            _forwards.Add(forward);
            return forward;
        }
    }

    /// <summary>Runs a Linux program with independent binary streams and returns its exit code.</summary>
    /// <remarks>A session runs one command at a time. Null input sends EOF. Null output sinks discard bytes.
    /// The caller owns the streams and their async operations should honor cancellation.
    /// A signaled process returns 128 plus the Linux signal number.</remarks>
    public async Task<int> RunAsync(string executable, IReadOnlyList<string>? arguments = null,
        Stream? standardInput = null, Stream? standardOutput = null, Stream? standardError = null,
        string? workingDirectory = null, CancellationToken cancellationToken = default)
    {
        byte[] open = GuestCommand.CreateOpen(executable, arguments, workingDirectory);
        if (standardInput is { CanRead: false }) throw new ArgumentException("The stream must be readable.", nameof(standardInput));
        if (standardOutput is { CanWrite: false }) throw new ArgumentException("The stream must be writable.", nameof(standardOutput));
        if (standardError is { CanWrite: false }) throw new ArgumentException("The stream must be writable.", nameof(standardError));

        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        await _commands.WaitAsync(running.Token).ConfigureAwait(false);
        try
        {
            return await GuestCommand.RunAsync(_control, open, standardInput, standardOutput, standardError, running.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            _commands.Release();
        }
    }

    internal async Task<int> RunOciProcessAsync(string[] arguments, string stopSignal, Stream? standardOutput,
        Stream? standardError, CancellationToken cancellationToken)
    {
        byte[] open = GuestCommand.CreateOpen($"/run/kw-lower/{MountBoot.OciLauncher}", arguments, "/");
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        await _commands.WaitAsync(opening.Token).ConfigureAwait(false);
        try
        {
            return await GuestCommand.RunOciProcessAsync(_control, open, stopSignal, standardOutput, standardError,
                _lifetime, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commands.Release();
        }
    }

    /// <summary>Copies a Linux file from an absolute guest path into a caller-owned stream.</summary>
    public Task ReadFileAsync(string path, Stream destination, CancellationToken cancellationToken = default)
    {
        ValidateGuestPath(path);
        ArgumentNullException.ThrowIfNull(destination);
        return CopyFileAsync(path, "/bin/cat", ["--", path], null, destination, cancellationToken);
    }

    /// <summary>Creates or truncates a Linux file and copies bytes from a caller-owned stream into it.</summary>
    public Task WriteFileAsync(string path, Stream source, CancellationToken cancellationToken = default)
    {
        ValidateGuestPath(path);
        ArgumentNullException.ThrowIfNull(source);
        return CopyFileAsync(path, "/bin/sh", ["-c", "exec /bin/cat > \"$1\"", "unkernel-write", path], source, null,
            cancellationToken);
    }

    private async Task CopyFileAsync(string path, string executable, string[] arguments, Stream? input, Stream? output,
        CancellationToken cancellationToken)
    {
        using var error = new MemoryStream();
        int exit = await RunAsync(executable, arguments, input, output, error, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (exit != 0)
        {
            string message = Encoding.UTF8.GetString(error.ToArray()).TrimEnd();
            throw new IOException($"Linux file operation failed for '{path}' (exit {exit}). {message}");
        }
    }

    private static void ValidateGuestPath(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path[0] != '/' || path.Contains('\0'))
        {
            throw new ArgumentException("An absolute Linux path without NUL is required.", nameof(path));
        }
    }

    internal async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                try
                {
                    int exit = _rootfs switch
                    {
                        { IsOci: true } => await RunAsync("/run/kw-lower/bin/busybox", ["true"],
                            cancellationToken: cancellationToken).ConfigureAwait(false),
                        not null => await RunAsync("/bin/sh", ["-c", RootfsImage.CheckCommand],
                            cancellationToken: cancellationToken).ConfigureAwait(false),
                        _ => await RunAsync("/bin/true", cancellationToken: cancellationToken).ConfigureAwait(false)
                    };
                    if (_rootfs is { IsOci: false } && exit != 0)
                        throw new InvalidDataException($"'{_rootfs.ImagePath}' did not boot a {RootfsImage.SupportedDistributions} root filesystem.");
                    if (exit != 0) throw new IOException($"The Linux readiness check exited with code {exit}.");
                    return;
                }
                catch (GuestConnectionRefusedException)
                {
                    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
                    await Task.Delay(100, waiting.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await Completion.ConfigureAwait(false);
            throw new IOException("Linux stopped before its command service was ready.", ex);
        }
    }

    private void RunGuest(KernelBoot.CompiledKernel kernel, string bootDirectory, Stream? console, Action<string> report,
        bool enableNetwork)
    {
        using var rootfs = _rootfs;
        using var control = _control;
        using var wake = _lifetime.Register(control.Wake);
        try
        {
            report("Preparing the guest boot environment.");
            const string loopback = "/bin/busybox ip link set lo up\n";
            string script = InitScript + (enableNetwork ? GuestNetwork.SetupScript : loopback) + "exec /usr/bin/kwbox tty serve";
            using var boot = rootfs is null ? MountBoot.Create(bootDirectory, script) : null;
            KernelBoot.Run(kernel, boot?.DirectoryPath ?? bootDirectory,
                boot is null ? RootfsImage.BootArguments : MountBoot.BootArgs, new KernelScheduler(),
                new Dictionary<string, DirectoryExport>(), inheritInput: false, console, control, report, _lifetime,
                enableNetwork: enableNetwork, rootfs: rootfs);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (WasmtimeException ex) when (ex.ExitCode == 0) { }
        finally
        {
            _stop.Cancel();
        }
    }

    /// <summary>Stops Linux and releases the session's boot resources.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask(_disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        _stop.Cancel();
        try
        {
            await Completion.ConfigureAwait(false);
        }
        catch
        {
            // Completion exposes the guest failure even if it happened before disposal.
        }
        try
        {
            await Task.WhenAll(_forwards.Select(forward => forward.DisposeAsync().AsTask())).ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
